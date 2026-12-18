using System.Diagnostics.Metrics;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    [Test]
    public void Maps_repository_metadata_changes_and_reads_topic_and_property_values()
    {
        var edited = new ReviewWebhookEvent("repository", "edited", JsonSerializer.SerializeToElement(new
        {
            repository = new { id = 1001, full_name = "org/repo", topics = new[] { "review" },
                custom_properties = new { tier = new[] { "gold", "silver" } } },
        }), null, false);
        ReviewWebhookEvents.Map(edited, "/antiphon").Kind.ShouldBe(ReviewTriggerKind.RepositoryMetadataChanged);
        var row = new Antiphon.Server.Application.Core.ReviewTriggerRepository(
            Antiphon.Server.Domain.Enums.ReviewHost.GitHub, "key", "org/repo", "org", false,
            Metadata: ReviewWebhookEvents.Metadata(edited));
        var selector = new Antiphon.Server.Application.Core.ReviewRepositorySelector("Review", new("tier", "gold"));
        selector.Matches(row).ShouldBeTrue();
        var refresh = edited with
        {
            EventType = "custom_property_values",
            Action = "updated",
            Payload = JsonSerializer.SerializeToElement(new
            {
                repository = new { id = 1001, full_name = "org/repo" },
                new_property_values = new[] { new { property_name = "tier", value = "silver" } },
            }),
        };
        ReviewWebhookEvents.Map(refresh, "/antiphon").Kind.ShouldBe(ReviewTriggerKind.RepositoryMetadataChanged);
        selector.Matches(row with { Metadata = row.Metadata! with
            { CustomProperties = ReviewWebhookEvents.Metadata(refresh).CustomProperties } }).ShouldBeFalse();
    }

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
        (merged.Kind, merged.PrNumber, merged.Reason).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)43, "merged"));
        (Map(Command).Kind, Map(Command).PrNumber).ShouldBe((ReviewTriggerKind.Command, (int?)42));
        var reply = Map(ThreadReply);
        (reply.Kind, reply.PrNumber, reply.Repo).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)44, "example-org/other-repo"));
        var push = Map(BasePush);
        (push.Kind, push.Branch).ShouldBe((ReviewTriggerKind.BaseMoved, "main"));
    }

    [Test]
    public void Plain_PR_comments_map_and_redacted_unused_or_bad_messages_are_ignored()
    {
        Map(Command.Replace("/antiphon review focus", "Looks good")).Kind.ShouldBe(ReviewTriggerKind.RefreshPullRequest);
        var issueComment = Map(Command.Replace("pull_request", "not_pull_request", StringComparison.Ordinal));
        (issueComment.Kind, issueComment.PrNumber).ShouldBe((ReviewTriggerKind.Ignore, (int?)null));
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
    public async Task The_dispatcher_drops_irrelevant_repos_and_dedupes_PR_events()
    {
        var actions = new FakeActions();
        var health = Health(enabled: true);
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);

        (await dispatcher.HandleAsync(Map(ThreadReply), CancellationToken.None)).ShouldBeFalse("other-repo is not allowlisted");
        (await dispatcher.HandleAsync(Map(Synchronize), CancellationToken.None)).ShouldBeTrue();
        (await dispatcher.HandleAsync(Map(Synchronize), CancellationToken.None)).ShouldBeFalse("the same derived key again");
        actions.Calls.ShouldBe(["refresh example-org/example-repo#42"]);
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
        actions.Calls.ShouldBe(["refresh example-org/example-repo#42", "refresh example-org/example-repo#42"]);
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

    [Test]
    public void Used_types_distinguish_known_ignores_from_unknown_actions_and_missing_fields()
    {
        Map(Synchronize.Replace("synchronize", "review_requested")).Kind.ShouldBe(ReviewTriggerKind.Ignore);
        Map(Synchronize.Replace("synchronize", "future_action")).Kind.ShouldBe(ReviewTriggerKind.Unrecognised);
        Map(Synchronize.Replace("2222222222222222222222222222222222222222", "")).Reason.ShouldBe("no head SHA");
        Map(Synchronize.Replace("\"number\"","\"other\"")).Reason.ShouldBe("no pull request");
        Map(ThreadReply.Replace("created", "future_action")).Kind.ShouldBe(ReviewTriggerKind.Unrecognised);
        Map(Command.Replace("\"body\"", "\"other\"")).Kind.ShouldBe(ReviewTriggerKind.Unrecognised);
        Map(BasePush.Replace("\"after\"", "\"other\"")).Kind.ShouldBe(ReviewTriggerKind.Unrecognised);
    }

    [Test]
    public async Task Unrecognised_deliveries_poll_only_the_allowlisted_repo_once_per_window()
    {
        using var fixture = new CoverageFixture();
        var actions = new FakeActions();
        var dispatcher = new ReviewTriggerDispatcher(actions, fixture.Health, NullLogger<ReviewTriggerDispatcher>.Instance,
            fixture.Ledger, fixture.Coverage);

        async Task Send(string delivery, string repo = "example-org/example-repo")
        {
            var evt = OpenEvent(delivery) with { Action = "future_action" };
            var action = ReviewWebhookEvents.Map(evt, "/antiphon") with { Repo = repo };
            await dispatcher.HandleAsync(action, default, evt);
        }

        await Send("a");
        await Send("a");
        await Send("b");
        await Send("outside", "outside/repo");
        actions.Calls.ShouldBe(["fallback example-org/example-repo"]);
        fixture.Clock.Advance(TimeSpan.FromSeconds(60));
        await Send("c");
        actions.Calls.Count.ShouldBe(2);
        fixture.Store.Notes.Count(n => n.Kind == "unrecognised").ShouldBe(3);
        fixture.Store.Notes.Where(n => n.Kind == "fallback_poll").ShouldAllBe(n => n.Details.GetProperty("changed").GetBoolean());
        fixture.Health.ToDto().Unrecognised.ShouldBe(3);
        fixture.Health.ToDto().FallbackPolls.ShouldBe(2);
    }

    [Test]
    public async Task Failed_decode_keeps_the_header_identifiers_and_has_no_fallback_without_a_repo()
    {
        using var fixture = new CoverageFixture();
        var dispatcher = new ReviewTriggerDispatcher(new FakeActions(), fixture.Health, NullLogger<ReviewTriggerDispatcher>.Instance,
            fixture.Ledger, fixture.Coverage);
        var (evt, error) = ReviewWebhookEvents.Decode(null, new Dictionary<string, string>
        {
            ["X-GitHub-Event"] = "pull_request",
            ["X-GitHub-Delivery"] = "delivery",
        }, "bad JSON with private text", new ReviewKafkaEnvelopeSettings(), out var partial);
        evt.ShouldBeNull();
        error.ShouldNotBeNull();
        await dispatcher.DecodeFailedAsync(error, partial, default);

        var note = fixture.Store.Notes.ShouldHaveSingleItem();
        (note.Kind, note.EventType, note.DeliveryId, note.Reason).ShouldBe(("unrecognised", "pull_request", "delivery", "not JSON"));
        fixture.Health.ToDto().DecodeFailures.ShouldBe(1);
        fixture.Health.ToDto().FallbackPolls.ShouldBe(0);
    }

    [Test]
    public async Task The_ledger_distinguishes_covered_late_and_missed_changes()
    {
        using var fixture = new CoverageFixture();
        await fixture.OpenAsync("first", 10);
        fixture.ObserveOpen(10);
        fixture.ObserveOpen(11);
        fixture.ObserveOpen(12);
        fixture.Store.Notes.ShouldBeEmpty();

        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        await fixture.OpenAsync("late", 11);
        var late = fixture.Store.Notes.ShouldHaveSingleItem();
        (late.Kind, late.Pr, late.DeliveryId).ShouldBe(("late", (int?)11, "late"));
        late.Details.GetProperty("delaySeconds").GetDouble().ShouldBe(10);

        fixture.Clock.Advance(TimeSpan.FromSeconds(291));
        await fixture.Ledger.FlushAsync(default);
        var missed = fixture.Store.Notes.Last();
        (missed.Kind, missed.Pr).ShouldBe(("missed", (int?)12));
        missed.Details.GetProperty("stream").GetProperty("Healthy").GetBoolean().ShouldBeFalse();
        fixture.Health.ToDto().Missed.ShouldBe(1);
        fixture.Health.ToDto().Late.ShouldBe(1);
    }

    [Test]
    public async Task A_tracked_PR_in_an_unenrolled_repo_supplies_coverage_evidence()
    {
        using var fixture = new CoverageFixture();
        var actions = new FakeActions { Enrolled = false };
        var dispatcher = new ReviewTriggerDispatcher(actions, fixture.Health, NullLogger<ReviewTriggerDispatcher>.Instance,
            fixture.Ledger, fixture.Coverage);
        fixture.ObserveOpen(11);
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        var evt = OpenEvent("tracked-late", 11);
        (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        fixture.Store.Notes.ShouldHaveSingleItem().Kind.ShouldBe("late");
        fixture.Health.ToDto().FallbackPolls.ShouldBe(0);
    }

    [Test]
    public async Task Judgement_requires_enabled_kafka_and_changes_since_consumer_start()
    {
        using var beforeStart = new CoverageFixture(start: false);
        beforeStart.ObserveOpen(10);
        beforeStart.Health.Started();
        beforeStart.ObserveOpen(11, beforeStart.Clock.GetUtcNow().UtcDateTime.AddSeconds(-1));
        beforeStart.ObserveOpen(12, trigger: "event");
        beforeStart.Clock.Advance(TimeSpan.FromMinutes(6));
        await beforeStart.Ledger.FlushAsync(default);
        beforeStart.Store.Notes.ShouldBeEmpty();

        using var disabled = new CoverageFixture(enabled: false);
        disabled.ObserveOpen(10);
        disabled.Clock.Advance(TimeSpan.FromMinutes(6));
        await disabled.Ledger.FlushAsync(default);
        disabled.Store.Notes.ShouldBeEmpty();
    }

    [Test]
    public void Payload_shape_contains_bounded_paths_and_kinds_only()
    {
        var payload = JsonSerializer.SerializeToElement(new { comment = new { body = "this-is-a-private-body" },
            commits = new[] { new { title = "privateTitle", files = new[] { "privateFile" } } } });
        var shape = ReviewTriggerCoverage.Shape(payload);
        shape["$.comment.body"].ShouldBe("String");
        shape["$.commits[].files[]"].ShouldBe("String");
        JsonSerializer.Serialize(shape).ShouldNotContain("private");
        var wide = JsonSerializer.SerializeToElement(Enumerable.Range(0, 100).ToDictionary(n => $"key{n}", n => n));
        ReviewTriggerCoverage.Shape(wide).Count.ShouldBe(64);
    }

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(2);

    [Test]
    public async Task C2573_status_timing_includes_routing_and_stops_at_handoff()
    {
        var clock = new FakeTimeProvider();
        using var telemetry = new DispatchTelemetry();
        await using var broker = new Broker(clock, telemetry);
        var run = broker.Workers.Seed(7);
        var delivery = Guid.NewGuid();
        var hold = new ReadGate();
        broker.Workers.Host.BeforeGetPullRequest = (_, ct) => hold.Wait(ct);
        broker.Interrupt = at => clock.Advance(TimeSpan.FromMilliseconds(at == "route" ? 1250 : 250));
        telemetry.Listen(() => ReviewTriggerReceipt.Current is { } receipt && ReferenceEquals(receipt, broker.Receipt));

        var read = broker.Read(Broker.Record(0, 10, delivery));
        try
        {
            await hold.Entered.Task.WaitAsync(Guard);
            read.IsCompletedSuccessfully.ShouldBeTrue("handoff returned");
            broker.Receipt.Completion.IsCompleted.ShouldBeFalse("worker still reading");
            telemetry.Timing("status", "acme/widgets", 1).ShouldBe((1.5, 1500L, LogLevel.Information), "status timing");
        }
        finally
        {
            hold.Release.TrySetResult();
            await Task.WhenAll(read, broker.Receipt?.Completion ?? Task.CompletedTask).WaitAsync(Guard);
        }

        broker.Workers.Saves.ShouldBe([new RefreshFixture.Save(delivery, broker.Workers.Id, 7, run, "live 7", "abc")]);
        broker.Workers.Queue.ToDto().Failed.ShouldBe(0L);
    }

    [Test]
    public async Task C2573_open_timing_includes_ledger_write()
    {
        using var fixture = new CoverageFixture();
        using var telemetry = new DispatchTelemetry();
        var actions = new FakeActions();
        var dispatcher = new ReviewTriggerDispatcher(actions, fixture.Health, telemetry, fixture.Ledger, fixture.Coverage,
            time: fixture.Clock);
        var delivery = Guid.NewGuid();
        var evt = OpenEvent(delivery.ToString("D"), 11);
        fixture.ObserveOpen(11);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.Write = write.Task;
        telemetry.Listen(() => CodeHostCallContext.Current.DeliveryId == delivery);

        var dispatch = dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt);
        bool handled;
        try
        {
            var note = fixture.Store.Notes.ShouldHaveSingleItem();
            (note.Kind, note.Pr, note.DeliveryId).ShouldBe(("late", (int?)11, evt.DeliveryId));
            dispatch.IsCompleted.ShouldBeFalse("ledger write pending");
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        finally
        {
            write.TrySetResult();
            handled = await dispatch.WaitAsync(Guard);
        }

        handled.ShouldBeTrue();
        actions.Calls.ShouldBe(["refresh example-org/example-repo#11"]);
        telemetry.Timing("pull_request", "example-org/example-repo", 0).ShouldBe((1d, 1000L, LogLevel.Debug), "ledger timing");
    }

    private sealed class DispatchTelemetry : ILogger<ReviewTriggerDispatcher>, IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(double Seconds, string? Unit, KeyValuePair<string, object?>[] Tags)> _samples = [];
        private readonly List<(LogLevel Level, Dictionary<string, object?> Fields)> _logs = [];

        public void Listen(Func<bool> isOurDelivery)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Antiphon.Review.Triggers" && instrument.Name == "antiphon.review.triggers.handle_duration")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((instrument, seconds, tags, _) =>
            {
                if (isOurDelivery())
                    _samples.Add((seconds, instrument.Unit, tags.ToArray()));
            });
            _listener.Start();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Debug or LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel) && state is IEnumerable<KeyValuePair<string, object?>> fields)
                _logs.Add((logLevel, fields.ToDictionary()));
        }

        public (double Seconds, long Milliseconds, LogLevel Level) Timing(string eventType, string repo, int tracked)
        {
            var sample = _samples.ShouldHaveSingleItem();
            sample.Unit.ShouldBe("s");
            sample.Tags.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, object?>("event", eventType));
            var (level, fields) = _logs.ShouldHaveSingleItem();
            fields["EventType"].ShouldBe(eventType);
            fields["Repo"].ShouldBe(repo);
            fields["Tracked"].ShouldBe(tracked);
            return (sample.Seconds, fields["Milliseconds"].ShouldBeOfType<long>(), level);
        }

        public void Dispose() => _listener.Dispose();
    }

    [Test]
    public async Task C2572_first_record_keeps_its_restart_position()
    {
        await using var busy = new Broker();
        var seven = busy.Workers.Seed(7);
        var eight = busy.Workers.Seed(8);
        var delivery = Guid.NewGuid();
        var record = Broker.Record(0, 10, delivery);
        var hold = new ReadGate();
        busy.Workers.Host.BeforeGetPullRequest = (_, ct) => hold.Wait(ct);
        ConsumeResult<string, string> restart;
        Task original;
        try
        {
            await busy.Read(record);
            await hold.Entered.Task.WaitAsync(Guard);
            busy.Journal.Take(2).ToArray().ShouldBe(["save 0/10", $"route {delivery}"], "first handoff");
            original = busy.Offsets.Oldest().ShouldNotBeNull();
            restart = busy.RestartRecord();
            await busy.Read(Broker.Record(0, 11));
            await busy.Read(Broker.Record(1, 50));
            await busy.Read(Broker.Record(1, 51));
            busy.Saved(0).ShouldBe([10L], "blocked prefix");
            busy.Saved(1).ShouldBe([50L, 51L, 52L], "independent prefix");
        }
        finally
        {
            hold.Release.TrySetResult();
        }
        await original.WaitAsync(Guard);
        await busy.Read(Broker.Record(1, 52));
        busy.Saved(0).ShouldBe([10L, 12L], "finished prefix");
        busy.CheckBoth(delivery, seven, eight);
        await Replay(restart, delivery, seven, eight);

        await using var failed = new Broker { FailSave = true };
        failed.Workers.Seed(7, run: seven);
        Exception? error = null;
        try { await failed.Read(record); }
        catch (Exception ex) { error = ex; }
        failed.Routes.Count.ShouldBe(0, "failed save");
        (failed.Attempts.Count, failed.Saved(0).Length, failed.Offsets.Uncommitted, failed.Workers.Queue.ToDto().Lanes)
            .ShouldBe((1, 0, 0, 0), "failed admission");
        failed.Workers.Saves.ShouldBeEmpty("failed save recipients");
        error.ShouldBeSameAs(failed.Failure, "save exception");
        await Replay(record, delivery, seven);

        foreach (var refuse in new[] { true, false })
        {
            await using var stopped = new Broker();
            var id = stopped.Workers.Seed(7);
            var key = Guid.NewGuid();
            var gate = new ReadGate();
            stopped.Workers.Host.BeforeGetPullRequest = (_, ct) => gate.Wait(ct);
            if (refuse) stopped.Workers.Queue.Dispose();
            await stopped.Read(Broker.Record(0, 10, key));
            if (!refuse)
            {
                await gate.Entered.Task.WaitAsync(Guard);
                stopped.Workers.Queue.Dispose();
                await gate.Exited.Task.WaitAsync(Guard);
                await stopped.Idle();
                stopped.Receipt.Completion.IsCompleted.ShouldBeFalse("shutdown receipt");
            }
            await stopped.Read(Broker.Record(0, 11));
            stopped.Saved(0).Last().ShouldBe(10L, refuse ? "refused enqueue" : "shutdown prefix");
            stopped.Workers.Saves.ShouldBeEmpty("shutdown writes");
            stopped.Workers.Queue.ToDto().Failed.ShouldBe(0L, "shutdown failures");
            await Replay(stopped.RestartRecord(), key, id);
        }

        static async Task Replay(ConsumeResult<string, string> retained, Guid key, Guid id, Guid? sibling = null)
        {
            await using var fresh = new Broker();
            fresh.Workers.Seed(7, run: id);
            if (sibling.HasValue) fresh.Workers.Seed(8, "C", sibling);
            fresh.Workers.Host.Pr(7).HeadSha = "B";
            await fresh.Read(retained);
            await fresh.WaitForReceiptAndOffset();
            await fresh.Read(Broker.Record(0, 11));
            fresh.Workers.Saves.Single(s => s.Pr == 7).Head.ShouldBe("B", "replayed head");
            fresh.Workers.Saves.ShouldBe([new RefreshFixture.Save(key, fresh.Workers.Id, 7, id, "live 7", "B", "B")], "replay recipients");
            fresh.Saved(0).Last().ShouldBe(12L, "replay committed");
            fresh.Workers.Queue.ToDto().Failed.ShouldBe(0L, "replay failures");
        }
    }

    [Test]
    public async Task C2572_reassignment_joins_unfinished_delivery()
    {
        await using var broker = new Broker();
        var seven = broker.Workers.Seed(7);
        var eight = broker.Workers.Seed(8);
        var delivery = Guid.NewGuid();
        var record = Broker.Record(0, 10, delivery);
        var first = new ReadGate();
        var second = new ReadGate();
        broker.Workers.Host.BeforeGetPullRequest = (target, ct) => (target.PrNumber == 7 ? first : second).Wait(ct);
        await broker.Read(record, high: 12);
        var original = broker.Offsets.Oldest().ShouldNotBeNull();
        Task? duplicate = null, replay = null;
        try
        {
            await first.Entered.Task.WaitAsync(Guard);
            broker.Workers.Health.ToDto().Lag.ShouldBe(1L, "initial lag");
            (broker.Routes.Count, broker.Applies.Count).ShouldBe((1, 1), "original handoff");
            broker.Offsets.Drop([0]);
            duplicate = broker.Read(record, high: 12);
            duplicate.IsCompleted.ShouldBeTrue("duplicate handoff");
            await duplicate;
            broker.Routes.Count.ShouldBe(1, "apply once");
            broker.Saved(0).Count(n => n > 10).ShouldBe(0, "duplicate prefix");
            broker.Saved(0).ShouldBe([10L, 10L], "assignment saves");
            replay = broker.Offsets.Oldest().ShouldNotBeNull();
            await broker.Read(Broker.Record(0, 11));
            var status = broker.Workers.Health.ToDto();
            (status.Lag, status.Refresh!.Running, status.Refresh.Waiting, broker.Offsets.Uncommitted, broker.Applies.Count)
                .ShouldBe((0L, 1, 1, 2, 1), "lag vs depth");
            first.Release.SetResult();
            await second.Entered.Task.WaitAsync(Guard);
            await broker.Read(Broker.Record(0, 12));
            broker.Workers.Saves.Count.ShouldBe(1, "first saved");
            broker.Saved(0).Last().ShouldBe(10L, "second pending");
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            await Task.WhenAll(original, duplicate ?? Task.CompletedTask, replay ?? Task.CompletedTask).WaitAsync(Guard);
        }
        await broker.Read(Broker.Record(0, 13, delivery));
        broker.Saved(0).ShouldBe([10L, 10L, 14L], "completed duplicate");
        broker.Routes.Count(d => d == delivery).ShouldBe(1, "one route");
        broker.Applies.ShouldBe([delivery], "one apply");
        broker.CheckBoth(delivery, seven, eight);
    }

    [Test]
    public async Task C2572_cancelled_handoff_allows_redelivery()
    {
        await using var broker = new Broker();
        var run = broker.Workers.Seed(7);
        foreach (var boundary in new[] { "route", "apply" })
        {
            var id = Guid.NewGuid();
            var offset = boundary == "route" ? 10 : 12;
            var record = Broker.Record(0, offset, id);
            using var interrupted = new CancellationTokenSource();
            broker.Interrupt = at => { if (at == boundary) interrupted.Cancel(); };
            await Should.ThrowAsync<OperationCanceledException>(() => broker.Read(record, ct: interrupted.Token));
            broker.Offsets.Uncommitted.ShouldBe(0, "cancelled offset");
            broker.Workers.Saves.Where(s => s.Delivery == id).ShouldBeEmpty("interrupted saves");
            broker.Interrupt = null;
            await broker.Read(record);
            broker.Routes.Count(d => d == id).ShouldBe(2, "retry route");
            await broker.WaitForReceiptAndOffset();
            await broker.Read(Broker.Record(0, offset + 1, id));
            // The duplicate can still be waiting on the dispatcher's cached completion.
            if (broker.Offsets.Oldest() is { } duplicate)
                await duplicate.WaitAsync(Guard);
            await broker.Read(Broker.Record(1, offset)); // Trigger a commit without consuming more of partition 0.
            broker.Routes.Count(d => d == id).ShouldBe(2, "completed routes");
            broker.Applies.Count(d => d == id).ShouldBe(1, "completed applies");
            broker.Workers.Saves.Where(s => s.Delivery == id).ToArray().ShouldBe(
                [new RefreshFixture.Save(id, broker.Workers.Id, 7, run, "live 7", "abc")], "retry recipient");
            broker.Saved(0).Last().ShouldBe(offset + 2L, "retry committed");
        }
        broker.Workers.Queue.ToDto().Failed.ShouldBe(0L, "retry failures");
    }

    private sealed class ReadGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task Wait(CancellationToken ct)
        {
            Entered.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            finally { Exited.TrySetResult(); }
        }
    }

    // One group and topic. Keep broker positions separate from committed offsets and recipient saves.
    private sealed class Broker : IReviewTriggerActions, IAsyncDisposable
    {
        private const string Topic = "reviews";
        private readonly ReviewKafkaTriggerConsumer _handler;
        private readonly IConsumer<string, string> _consumer;
        private readonly Dictionary<TopicPartition, (Offset Position, Offset High)> _positions = [];
        private readonly Dictionary<TopicPartitionOffset, ConsumeResult<string, string>> _log = [];
        private readonly List<TopicPartitionOffset> _commits = [];
        public List<TopicPartitionOffset> Attempts { get; } = [];
        public List<string> Journal { get; } = [];
        public List<Guid> Routes { get; } = [];
        public List<Guid> Applies { get; } = [];
        public Action<string>? Interrupt { get; set; }
        public bool FailSave { get; init; }
        public Exception Failure { get; } = new InvalidOperationException("injected save failure");
        public RefreshFixture Workers { get; } = new();
        public ReviewKafkaOffsets Offsets { get; } = new();
        public ReviewTriggerReceipt Receipt { get; private set; } = null!;

        public Broker(TimeProvider? time = null, ILogger<ReviewTriggerDispatcher>? logger = null)
        {
            var dispatcher = new ReviewTriggerDispatcher(this, Workers.Health, logger ?? NullLogger<ReviewTriggerDispatcher>.Instance,
                time: time);
            _handler = new(Options.Create(new ReviewTriggerSettings { Kafka = new() { Enabled = true, Topic = Topic } }),
                Options.Create(new ReviewPollingSettings()), new ConfigurationBuilder().Build(), dispatcher,
                Workers.Health, NullLogger<ReviewKafkaTriggerConsumer>.Instance);
            _consumer = RefreshFixture.Port.For<IConsumer<string, string>>(Call);
            Workers.Health.Started();
        }

        public static ConsumeResult<string, string> Record(int partition, long offset, Guid? delivery = null) => new()
        {
            Topic = Topic, Partition = partition, Offset = offset,
            Message = new()
            {
                Headers = new()
                {
                    { "X-GitHub-Event", Encoding.UTF8.GetBytes(delivery is null ? "star" : "status") },
                    { "X-GitHub-Delivery", Encoding.UTF8.GetBytes((delivery ?? Guid.NewGuid()).ToString("D")) },
                },
                Value = """{"repository":{"id":1,"full_name":"acme/widgets"},"state":"success","sha":"abc"}""",
            },
        };

        public Task Read(ConsumeResult<string, string> record, long? high = null, CancellationToken ct = default)
        {
            _log[record.TopicPartitionOffset] = record;
            var next = record.Offset.Value + 1;
            _positions[record.TopicPartition] = (next, high ?? next);
            return _handler.HandleRecordAsync(_consumer, Offsets, record, Topic, new(), ct);
        }

        public long[] Saved(int partition) => _commits.Where(o => o.Partition.Value == partition).Select(o => o.Offset.Value).ToArray();
        public ConsumeResult<string, string> RestartRecord() => _log[_commits.Last(o => o.Partition.Value == 0)];

        // Receipt.Completion creates a new WhenAll. The next read commits against the one the consumer kept.
        public Task WaitForReceiptAndOffset() =>
            Task.WhenAll(Receipt.Completion, Offsets.Oldest() ?? Task.CompletedTask).WaitAsync(Guard);

        private object? Call(string method, object?[] args)
        {
            switch (method)
            {
                case "get_Assignment": return _positions.Keys.ToList();
                case "Position": return _positions[(TopicPartition)args[0]!].Position;
                case "GetWatermarkOffsets": return new WatermarkOffsets(0, _positions[(TopicPartition)args[0]!].High);
                case "Commit" when args is [IEnumerable<TopicPartitionOffset> offsets]:
                    var batch = offsets.ToArray();
                    Attempts.AddRange(batch);
                    if (FailSave && Attempts.Count == batch.Length) throw Failure;
                    foreach (var saved in batch)
                    {
                        _commits.Add(saved);
                        Journal.Add($"save {saved.Partition.Value}/{saved.Offset.Value}");
                    }
                    return null;
                default: throw new NotSupportedException(method);
            }
        }

        public Task<ReviewTriggerRoute?> RouteAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct)
        {
            var id = Guid.Parse(action.DeliveryId!);
            Journal.Add($"route {id}");
            Routes.Add(id);
            Interrupt?.Invoke("route");
            ct.ThrowIfCancellationRequested();
            return Workers.Actions.RouteAsync(action, evt, ct);
        }

        public Task ApplyAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct)
        {
            Interrupt?.Invoke("apply");
            ct.ThrowIfCancellationRequested();
            Receipt = ReviewTriggerReceipt.Current!;
            Applies.Add(Guid.Parse(action.DeliveryId!));
            return Workers.Actions.ApplyAsync(route, action, evt, ct);
        }

        public Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct) => throw new NotSupportedException();
        public Task PollAllAsync(CancellationToken ct) => throw new NotSupportedException();

        public void CheckBoth(Guid delivery, Guid seven, Guid eight)
        {
            Workers.Saves.ShouldBe([new RefreshFixture.Save(delivery, Workers.Id, 7, seven, "live 7", "abc"),
                new RefreshFixture.Save(delivery, Workers.Id, 8, eight, "live 8", "abc")], "both recipients");
            Workers.Queue.ToDto().Failed.ShouldBe(0L, "worker failures");
        }

        public async Task Idle()
        {
            using var guard = new CancellationTokenSource(Guard);
            while (Workers.Queue.ToDto().Running > 0)
                await Task.Delay(1, guard.Token);
        }

        public async ValueTask DisposeAsync()
        {
            Workers.Queue.Dispose();
            await Idle();
            _handler.Dispose();
            Workers.Dispose();
        }
    }

    private static ReviewWebhookEvent OpenEvent(string delivery, int pr = 42) => new("pull_request", "opened",
        JsonSerializer.SerializeToElement(new { number = pr, pull_request = new { head = new { sha = "abc" } },
            repository = new { full_name = "example-org/example-repo" } }), delivery, false);

    private sealed class CoverageFixture : IDisposable
    {
        private readonly ServiceProvider _services;
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero));
        public FakeCoverageStore Store { get; } = new();
        public ReviewTriggerHealth Health { get; }
        public ReviewTriggerCoverage Coverage { get; }
        public ReviewTriggerLedger Ledger { get; }

        public CoverageFixture(bool enabled = true, bool start = true)
        {
            _services = new ServiceCollection().AddSingleton<IReviewTriggerCoverageStore>(Store).BuildServiceProvider();
            var options = Options.Create(new ReviewTriggerSettings { Kafka = new() { Enabled = enabled } });
            Health = new(options, Options.Create(new ReviewPollingSettings()), Clock);
            Coverage = new(_services.GetRequiredService<IServiceScopeFactory>(), Health, Clock, NullLogger<ReviewTriggerCoverage>.Instance);
            Ledger = new(options, Health, Coverage, Clock);
            if (start)
                Health.Started();
        }

        public Task OpenAsync(string delivery, int pr)
        {
            var evt = OpenEvent(delivery, pr);
            return Ledger.EventAsync("example-org/example-repo", evt, ReviewWebhookEvents.Map(evt, "/antiphon"), default);
        }

        public void ObserveOpen(int pr, DateTime? changedAt = null, string trigger = "timer") =>
            Ledger.Observe("example-org/example-repo", trigger, pr, ReviewTriggerChange.Open, "abc", changedAt, null);

        public void Dispose() => _services.Dispose();
    }

    private sealed class FakeCoverageStore : IReviewTriggerCoverageStore
    {
        public List<ReviewTriggerCoverageNote> Notes { get; } = [];
        public Task Write { get; set; } = Task.CompletedTask;
        public Task AddAsync(ReviewTriggerCoverageNote note, CancellationToken ct)
        {
            Notes.Add(note);
            return Write;
        }

        public Task<IReadOnlyList<ReviewTriggerCoverageGroup>> ReportAsync(DateTimeOffset since, string? kind, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> PruneBatchAsync(DateTimeOffset before, CancellationToken ct) => throw new NotSupportedException();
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
        public bool Enrolled { get; init; } = true;

        public Task<ReviewTriggerRoute?> RouteAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct) =>
            Task.FromResult<ReviewTriggerRoute?>(string.Equals(action.Repo, _repo.Repo, StringComparison.OrdinalIgnoreCase)
                ? new(_repo, "repository", Enrolled, []) : null);

        public Task ApplyAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct) =>
            action.Branch is { } branch ? BaseMovedAsync(route.Repo, branch, ct)
                : RefreshPullRequestAsync(route.Repo, action.PrNumber!.Value, ct);

        public Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct)
        {
            Calls.Add($"fallback {repo.Repo}");
            return Task.FromResult(new ReviewPollingRepoPassDto(repo.Repo, 1, 1, 0, 0, null));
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
