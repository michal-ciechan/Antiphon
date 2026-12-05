using System.Collections.Concurrent;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0143 S1–S4. Shared-Postgres: every assertion is scoped to a row this test created.
/// <see cref="NotInParallelAttribute"/> with no group key — the sweep walks every Running
/// session of an eligible kind, so it must not run concurrently with anything creating such
/// rows (the AgentSupervisionTests group-key mistake).
/// </summary>
[Category("Integration")]
[NotInParallel]
public sealed class SubscriptionUsageMonitorTests
{
    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    private static Task<BridgeQueueHarness> CreateHarnessAsync() =>
        ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions { AlwaysOn = true });

    [Test]
    public async Task Standing_Codex_collects_every_slot_with_zero_live_sessions()
    {
        await using var fixture = await StandingFixture.CreateAsync();
        await using var db = fixture.OpenDb();
        (await db.AgentSessions.AnyAsync()).ShouldBeFalse();

        var collected = new List<int>();
        for (var slot = 0; slot < 3; slot++)
        {
            collected.Add(await fixture.Service().SweepAsync(CancellationToken.None));
            fixture.Clock.Advance(TimeSpan.FromMinutes(30));
        }

        collected.ShouldBe([1, 1, 1], "the standing Codex account is due in each UTC slot without a live session");
        var points = await fixture.PointsAsync();
        points.Select(p => p.SlotAt).ShouldBe(Enumerable.Range(0, 3).Select(i => StandingFixture.Start.UtcDateTime.AddMinutes(i * 30)));
        foreach (var point in points)
        {
            point.BindingId.ShouldBe(fixture.Enrollment.BindingId);
            point.Generation.ShouldBe(fixture.Enrollment.Generation);
            point.Provider.ShouldBe(AgentKind.Codex);
            point.Bucket.ShouldBe("codex");
            point.Outcome.ShouldBe(SubscriptionQuotaObservationOutcome.Observed);
            point.PrimaryDurationMinutes.ShouldBe(300);
            point.PrimaryRemainingPercent.ShouldBe(73);
            point.PrimaryResetsAt.ShouldBe(point.ObservedAt.AddHours(2));
            point.SecondaryDurationMinutes.ShouldBe(10080);
            point.SecondaryResetsAt.ShouldBeNull();
        }
        fixture.Probe.Requests.Count.ShouldBe(3);
        (await db.AgentSessions.AnyAsync()).ShouldBeFalse();
        (await db.SubscriptionUsageSamples.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    [Arguments("omitted", null, 1)]
    [Arguments("zero", 0, 1)]
    [Arguments("older-runner", null, 0)]
    public async Task Standing_Codex_phone_home_distinguishes_omitted_and_zero_percent(
        string scenario, int? expectedPercent, int expectedRequests)
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var fixture = await StandingFixture.CreateAsync(host);
        var capabilities = new RunnerCapabilitiesDto("test", "test", "linux", false,
            Features: scenario == "older-runner" ? [] : [CodexQuotaReadRequest.Feature]);
        await using var peer = await host.ConnectPeerAsync(capabilities: capabilities);
        peer.Reply = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.ReadCodexQuota)
                return null;
            object primary = scenario == "omitted"
                ? new { durationMinutes = 300 }
                : new { durationMinutes = 300, remainingPercent = 0 };
            return new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(new
                {
                    request = frame.Payload,
                    status = CodexQuotaReadStatus.Observed,
                    primary,
                }, PhoneHomeFraming.Json));
        };
        var live = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(live);

        await fixture.Service().SweepAsync(CancellationToken.None);

        peer.RequestCount(PhoneHomeOperation.ReadCodexQuota).ShouldBe(expectedRequests);
        var point = (await fixture.PointsAsync()).ShouldHaveSingleItem();
        point.Outcome.ShouldBe(expectedPercent.HasValue
            ? SubscriptionQuotaObservationOutcome.Observed
            : SubscriptionQuotaObservationOutcome.Unavailable,
            "only a percentage supplied by a runner advertising the quota capability can become an observation");
        point.PrimaryRemainingPercent.ShouldBe(expectedPercent);
        point.PrimaryDurationMinutes.ShouldBe(expectedPercent.HasValue ? 300 : (int?)null);
    }

    [Test]
    public async Task Standing_Codex_requires_opt_in_and_a_bounded_unambiguous_enrollment()
    {
        var factory = new CountingScopeFactory();
        var settings = new SubscriptionUsageMonitoringSettings();
        settings.StandingCodexEnabled.ShouldBeFalse();
        settings.CodexEnrollments = [StandingFixture.NewEnrollment()];
        var service = new SubscriptionUsageMonitorService(factory, null!, null!, Options.Create(settings),
            new FakeTimeProvider(StandingFixture.Start), NullLogger<SubscriptionUsageMonitorService>.Instance);
        (await service.SweepAsync(CancellationToken.None)).ShouldBe(0);

        settings.StandingCodexEnabled = true;
        settings.CodexEnrollments = Enumerable.Range(0, CodexQuotaReadRequest.MaxEnrollments + 1)
            .Select(_ => StandingFixture.NewEnrollment()).ToArray();
        (await service.SweepAsync(CancellationToken.None)).ShouldBe(0);

        var first = settings.CodexEnrollments[0];
        settings.CodexEnrollments = [first, first with { Generation = 2 }];
        (await service.SweepAsync(CancellationToken.None)).ShouldBe(0);
        factory.CreateCount.ShouldBe(0);
    }

    [Test]
    [Arguments("request")]
    [Arguments("binding")]
    [Arguments("store")]
    [Arguments("generation")]
    public async Task Standing_Codex_drops_a_crossed_runner_reply(string changed)
    {
        await using var fixture = await StandingFixture.CreateAsync();
        fixture.Probe.Answer = (requested, _) => Task.FromResult<CodexQuotaReadResult?>(
            fixture.Good(changed switch
            {
                "request" => requested with { RequestId = Guid.NewGuid() },
                "binding" => requested with { BindingId = Guid.NewGuid() },
                "store" => requested with { RunnerStoreId = Guid.NewGuid() },
                "generation" => requested with { Generation = requested.Generation + 1 },
                _ => throw new InvalidOperationException("Unknown custody test case"),
            }));

        (await fixture.Service().SweepAsync(CancellationToken.None)).ShouldBe(0);
        (await fixture.PointsAsync()).ShouldBeEmpty();
        fixture.Probe.Requests.Count.ShouldBe(1);
    }

    [Test]
    public async Task Standing_Codex_discards_inflight_result_after_enrollment_rotates()
    {
        await using var fixture = await StandingFixture.CreateAsync();
        fixture.Probe.Answer = (requested, _) =>
        {
            fixture.Settings.CodexEnrollments = [fixture.Enrollment with { Generation = 2 }];
            return Task.FromResult<CodexQuotaReadResult?>(fixture.Good(requested));
        };
        (await fixture.Service().SweepAsync(CancellationToken.None)).ShouldBe(0);
        (await fixture.PointsAsync()).ShouldBeEmpty();

        fixture.Probe.Answer = (requested, _) => Task.FromResult<CodexQuotaReadResult?>(fixture.Good(requested));
        (await fixture.Service().SweepAsync(CancellationToken.None)).ShouldBe(1);
        (await fixture.PointsAsync()).ShouldHaveSingleItem().Generation.ShouldBe(2);
    }

    [Test]
    public async Task Standing_Codex_concurrent_hosts_converge_on_one_outcome_for_the_slot(CancellationToken ct)
    {
        await using var fixture = await StandingFixture.CreateAsync();
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        fixture.Probe.Answer = async (requested, token) =>
        {
            if (Interlocked.Increment(ref entered) == 2)
                together.SetResult();
            await together.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return fixture.Good(requested);
        };

        var counts = await Task.WhenAll(fixture.Service().SweepAsync(ct), fixture.Service().SweepAsync(ct));
        counts.Order().ShouldBe([0, 1]);
        (await fixture.PointsAsync()).ShouldHaveSingleItem().Outcome.ShouldBe(SubscriptionQuotaObservationOutcome.Observed);
        (await fixture.Service().SweepAsync(ct)).ShouldBe(0);
        fixture.Probe.Requests.Count.ShouldBe(2);
    }

    [Test]
    public async Task Standing_Codex_records_offline_and_retries_in_the_next_current_slot()
    {
        await using var fixture = await StandingFixture.CreateAsync();
        fixture.Probe.Answer = (_, _) => Task.FromResult<CodexQuotaReadResult?>(null);

        (await fixture.Service().SweepAsync(CancellationToken.None)).ShouldBe(1);
        var unavailable = (await fixture.PointsAsync()).ShouldHaveSingleItem();
        unavailable.Outcome.ShouldBe(SubscriptionQuotaObservationOutcome.Unavailable);
        unavailable.PrimaryRemainingPercent.ShouldBeNull();
        unavailable.SecondaryRemainingPercent.ShouldBeNull();

        fixture.Clock.Advance(TimeSpan.FromMinutes(95));
        fixture.Probe.Answer = (requested, _) => Task.FromResult<CodexQuotaReadResult?>(fixture.Good(requested));
        (await fixture.Service().SweepAsync(CancellationToken.None)).ShouldBe(1);
        var points = await fixture.PointsAsync();
        points.Count.ShouldBe(2);
        points[1].SlotAt.ShouldBe(StandingFixture.Start.UtcDateTime.AddMinutes(90));
        points[1].ObservedAt.ShouldBe(StandingFixture.Start.UtcDateTime.AddMinutes(95));
        points[1].Outcome.ShouldBe(SubscriptionQuotaObservationOutcome.Observed);
    }

    [Test]
    public async Task Standing_Codex_attempts_the_oldest_due_binding_first()
    {
        await using var fixture = await StandingFixture.CreateAsync();
        await using var db = fixture.OpenDb();
        var newer = fixture.Enrollment with { BindingId = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var older = fixture.Enrollment with { BindingId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") };
        fixture.Settings.CodexEnrollments = [newer, older];
        foreach (var (enrollment, minutesAgo) in new[] { (newer, 30), (older, 60) })
        {
            var slot = StandingFixture.Start.UtcDateTime.AddMinutes(-minutesAgo);
            db.SubscriptionQuotaObservations.Add(new SubscriptionQuotaObservation
            {
                BindingId = enrollment.BindingId, Generation = enrollment.Generation, SlotAt = slot,
                ObservedAt = slot, Provider = AgentKind.Codex, Bucket = "codex",
            });
        }
        await db.SaveChangesAsync();

        (await fixture.Service().SweepAsync(CancellationToken.None)).ShouldBe(2);
        fixture.Probe.Requests.Select(request => request.BindingId).ShouldBe([older.BindingId, newer.BindingId]);
    }

    [Test]
    public async Task Standing_Codex_prunes_slots_before_the_existing_quota_retention_cutoff()
    {
        await using var fixture = await StandingFixture.CreateAsync();
        await using var db = fixture.OpenDb();
        var settings = new RetentionSettings();
        var cutoff = StandingFixture.Start.UtcDateTime.AddDays(-settings.SubscriptionUsageRetentionDays);
        foreach (var slot in new[] { cutoff.AddMinutes(-30), cutoff })
        {
            db.SubscriptionQuotaObservations.Add(new SubscriptionQuotaObservation
            {
                BindingId = fixture.Enrollment.BindingId, Generation = fixture.Enrollment.Generation,
                SlotAt = slot, ObservedAt = slot.AddSeconds(5), Provider = AgentKind.Codex, Bucket = "codex",
            });
        }
        await db.SaveChangesAsync();
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(settings), audit, fixture.Clock,
            NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit));

        (await retention.PruneSubscriptionQuotaObservationsAsync(CancellationToken.None)).ShouldBe(1);
        (await fixture.PointsAsync()).ShouldHaveSingleItem().SlotAt.ShouldBe(cutoff);
    }

    private sealed class StandingFixture : IAsyncDisposable
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        private readonly IsolatedTestSchema _schema;
        private readonly ServiceProvider _provider;
        private readonly DbContextOptions<AppDbContext> _options;

        private StandingFixture(IsolatedTestSchema schema, PhoneHomeTestHost? host)
        {
            _schema = schema;
            _options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
            if (host is not null)
                Enrollment = Enrollment with { RunnerId = host.AllowedRunnerId, RunnerStoreId = host.StoreId };
            Settings.CodexEnrollments = [Enrollment];
            Probe = new FakeQuotaProbe(Enrollment.RunnerId)
            {
                Answer = (request, _) => Task.FromResult<CodexQuotaReadResult?>(Good(request)),
            };
            _provider = new ServiceCollection()
                .AddScoped(_ => OpenDb())
                .AddScoped<ISubscriptionQuotaObservationStore, SubscriptionQuotaObservationStore>()
                .AddSingleton<ICodexQuotaRunnerProbe>(host is null ? Probe : new PhoneHomeCodexQuotaRunnerProbe(host.Directory))
                .BuildServiceProvider();
        }

        public FakeTimeProvider Clock { get; } = new(Start);
        public CodexQuotaEnrollment Enrollment { get; } = NewEnrollment();
        public SubscriptionUsageMonitoringSettings Settings { get; } = new() { StandingCodexEnabled = true };
        public FakeQuotaProbe Probe { get; }

        public static async Task<StandingFixture> CreateAsync(PhoneHomeTestHost? host = null) =>
            new(await TestDbFixture.CreateIsolatedSchemaAsync(), host);

        public static CodexQuotaEnrollment NewEnrollment() => new()
        {
            BindingId = Guid.NewGuid(), Generation = 1,
            RunnerId = "synthetic-quota-runner", RunnerStoreId = Guid.NewGuid(),
        };

        public SubscriptionUsageMonitorService Service() => new(_provider.GetRequiredService<IServiceScopeFactory>(),
            null!, null!, Options.Create(Settings), Clock,
            NullLogger<SubscriptionUsageMonitorService>.Instance);

        public CodexQuotaReadResult Good(CodexQuotaReadRequest request) => new(request, CodexQuotaReadStatus.Observed,
            new CodexQuotaWindow(300, 73, Clock.GetUtcNow().AddHours(2)),
            new CodexQuotaWindow(10080, 45, null));

        public AppDbContext OpenDb() => new(_options);

        public async Task<List<SubscriptionQuotaObservation>> PointsAsync()
        {
            await using var db = OpenDb();
            return await db.SubscriptionQuotaObservations.AsNoTracking().OrderBy(p => p.SlotAt).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _schema.DisposeAsync();
        }
    }

    private sealed class FakeQuotaProbe(string expectedRunner) : ICodexQuotaRunnerProbe
    {
        public ConcurrentQueue<CodexQuotaReadRequest> Requests { get; } = new();
        public required Func<CodexQuotaReadRequest, CancellationToken, Task<CodexQuotaReadResult?>> Answer { get; set; }

        public Task<CodexQuotaReadResult?> ReadAsync(string runnerId, CodexQuotaReadRequest request, CancellationToken ct)
        {
            runnerId.ShouldBe(expectedRunner);
            Requests.Enqueue(request);
            return Answer(request, ct);
        }
    }

    [Test]
    public void Disabled_by_default()
    {
        var settings = new SubscriptionUsageMonitoringSettings();
        settings.Enabled.ShouldBeFalse();
        settings.IntervalMinutes.ShouldBe(30);
        settings.IncludeDegradedProviders.ShouldBeFalse();
        settings.MinPollIntervalMinutes.ShouldBe(25);
        settings.MaxSessionsPerSweep.ShouldBe(10);
        settings.PerSessionTimeoutSeconds.ShouldBe(20);
        settings.PanelTimeoutSeconds.ShouldBe(5);
        settings.OverlaySettleMs.ShouldBe(400);
        settings.ConsecutiveFailuresBeforeIncident.ShouldBe(3);
    }

    [Test]
    public async Task The_sweep_does_nothing_when_disabled()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);

        await SweepAsync(h, new SubscriptionUsageMonitoringSettings());

        h.Adapter.Inputs.ShouldBeEmpty();
        (await SamplesAsync(h.SessionId)).ShouldBeEmpty();
    }

    [Test]
    public async Task The_hosted_service_exits_without_ticking_when_disabled()
    {
        var factory = new CountingScopeFactory();
        var hosted = new SubscriptionUsageMonitorHostedService(
            factory,
            Options.Create(new SubscriptionUsageMonitoringSettings()),
            NullLogger<SubscriptionUsageMonitorHostedService>.Instance);

        await ((IHostedService)hosted).StartAsync(CancellationToken.None);
        await ((IHostedService)hosted).StopAsync(CancellationToken.None);

        factory.CreateCount.ShouldBe(0);
    }

    [Test]
    public async Task Codex_is_only_ever_sent_slash_status()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);
        h.Adapter.OnSubmitted = null;
        h.Adapter.SubmitAck = "\nWeekly limit:         3% left\n                       (resets 22:13 on 24 Aug)";

        await SweepAsync(h, FastSettings());

        string.Concat(h.Adapter.Inputs).ShouldContain("/status");
        string.Concat(h.Adapter.Inputs).ShouldNotContain("/usage");
        var sample = (await SamplesAsync(h.SessionId)).ShouldHaveSingleItem();
        sample.SourceCommand.ShouldBe("/status");
    }

    [Test]
    public async Task The_catalog_forbids_slash_usage_for_Codex_with_a_reason_at_runtime()
    {
        await using var h = await CreateHarnessAsync();
        var poll = new LocalCommandPoll(
            AgentKind.Codex, "/usage", [], OpensOverlay: false,
            OverlaySettleMs: 0, PanelTimeoutSeconds: 2);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => h.Queue.TryPollLocalCommandAsync(h.SessionId, poll, CancellationToken.None));
        ex.Message.ShouldContain("/usage");
        ex.Message.ShouldContain("reset", Case.Insensitive);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task Nothing_is_sent_to_a_session_that_is_not_idle()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.MarkWorkingAsync();

        await SweepAsync(h, FastSettings());

        h.Adapter.Inputs.ShouldBeEmpty();
        (await SamplesAsync(h.SessionId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Skips_a_session_that_is_not_Running_or_not_live()
    {
        await using var h = await CreateHarnessAsync();
        var stoppedId = await SeedRunningSessionAsync(h, AgentKind.Codex);
        await SetStatusAsync(stoppedId, SessionStatus.Stopped);
        h.Runtime.Register(stoppedId, new FakeAgentProtocolAdapter());

        var notLiveId = await SeedRunningSessionAsync(h, AgentKind.Codex);

        await SweepAsync(h, FastSettings());

        (await SamplesAsync(stoppedId)).ShouldBeEmpty();
        (await SamplesAsync(notLiveId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Skips_kinds_with_no_established_command()
    {
        await using var h = await CreateHarnessAsync();
        var openCodeId = await SeedRunningSessionAsync(h, AgentKind.OpenCode);
        var rawId = await SeedRunningSessionAsync(h, AgentKind.Raw);
        h.Runtime.Register(openCodeId, new FakeAgentProtocolAdapter());
        h.Runtime.Register(rawId, new FakeAgentProtocolAdapter());

        var eligible = SubscriptionUsageMonitorService.EligibleKinds(includeDegraded: false);
        eligible.ShouldNotContain(AgentKind.ClaudeCode);
        eligible.ShouldNotContain(AgentKind.OpenCode);
        eligible.ShouldNotContain(AgentKind.Raw);
        eligible.ShouldContain(AgentKind.Codex);

        await SweepAsync(h, FastSettings());

        h.Adapter.Inputs.ShouldBeEmpty();
        (await SamplesAsync(h.SessionId)).ShouldBeEmpty();
        (await SamplesAsync(openCodeId)).ShouldBeEmpty();
        (await SamplesAsync(rawId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Grok_is_skipped_while_it_is_Degraded()
    {
        await using var h = await CreateHarnessAsync();
        var grokId = await SeedRunningSessionAsync(h, AgentKind.Grok);
        var adapter = new FakeAgentProtocolAdapter { OnSubmitted = null };
        h.Runtime.Register(grokId, adapter);

        await SweepAsync(h, FastSettings());
        adapter.Inputs.ShouldBeEmpty();
        (await SamplesAsync(grokId)).ShouldBeEmpty();

        var includeDegraded = FastSettings();
        includeDegraded.IncludeDegradedProviders = true;
        adapter.SubmitAck = "\nWeekly limit (SuperGrok)\n[progress bar]  1%\nResets: August 28, 05:31";
        await SweepAsync(h, includeDegraded);

        string.Concat(adapter.Inputs).ShouldContain("/usage");
        (await SamplesAsync(grokId)).ShouldNotBeEmpty();
    }

    [Test]
    public async Task A_poll_with_no_composer_evidence_withholds_Enter_and_kills_nothing()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);
        h.Adapter.EchoTypedInputToScreen = false;
        h.Adapter.OnSubmitted = null;

        AgentStatus statusBefore;
        await using (var db = CreateContext())
        {
            statusBefore = await db.Agents.Where(a => a.Id == h.AgentId).Select(a => a.Status).SingleAsync();
        }

        var result = await h.Queue.TryPollLocalCommandAsync(
            h.SessionId, CodexPoll(), CancellationToken.None);

        result.ShouldBeOfType<LocalCommandPollResult.NotAccepted>();
        h.Adapter.Inputs.ShouldNotContain("\r");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();

        await using (var db = CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
            session.Status.ShouldBe(SessionStatus.Running);

            var agent = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
            agent.Status.ShouldBe(statusBefore);

            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == h.SessionId)).ShouldBe(0);
            (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId)).ShouldBe(0);
        }
    }

    [Test]
    public async Task A_local_command_poll_starts_no_manual_run_attempt()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);
        h.Adapter.OnSubmitted = null;
        h.Adapter.SubmitAck = "\nok";
        var cardId = await BindCardAsync(h);

        var result = await h.Queue.TryPollLocalCommandAsync(
            h.SessionId, CodexPoll(), CancellationToken.None);
        result.ShouldBeOfType<LocalCommandPollResult.Sent>();

        await Task.Delay(300);

        try
        {
            await using var db = CreateContext();
            (await db.RunAttempts.CountAsync(a => a.CardId == cardId)).ShouldBe(0);
            var card = await db.Cards.SingleAsync(c => c.Id == cardId);
            card.OwnerSessionId.ShouldBe(h.SessionId);
        }
        finally
        {
            await CleanupCardAsync(cardId);
        }
    }

    [Test]
    public async Task An_unparsable_panel_records_an_Unparsed_sample_rather_than_nothing()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);
        h.Adapter.OnSubmitted = null;
        h.Adapter.SubmitAck = "\nthis is not a usage panel at all";

        await SweepAsync(h, FastSettings());

        var sample = (await SamplesAsync(h.SessionId)).ShouldHaveSingleItem();
        sample.ParseStatus.ShouldBe(SubscriptionUsageParseStatus.Unparsed);
        sample.RawExcerpt.ShouldNotBeNullOrWhiteSpace();
        sample.SourceCommand.ShouldBe("/status");
    }

    [Test]
    public async Task Respects_the_per_session_minimum_interval()
    {
        await using var h = await CreateHarnessAsync();
        await SetKindAsync(h.SessionId, AgentKind.Codex);
        h.Adapter.OnSubmitted = null;
        h.Adapter.SubmitAck = "\nWeekly limit:         3% left\n                       (resets 22:13 on 24 Aug)";

        var settings = FastSettings();
        var service = new SubscriptionUsageMonitorService(
            h.Provider.GetRequiredService<IServiceScopeFactory>(),
            h.Queue,
            h.Runtime,
            Options.Create(settings),
            TimeProvider.System,
            NullLogger<SubscriptionUsageMonitorService>.Instance);
        await service.SweepAsync(CancellationToken.None);
        await service.SweepAsync(CancellationToken.None);
        (await SamplesAsync(h.SessionId)).Count.ShouldBe(1);

        await SweepAsync(h, settings);
        (await SamplesAsync(h.SessionId)).Count.ShouldBe(1, "a fresh service instance still sees the stored sample");
    }

    [Test]
    public async Task The_reader_returns_the_newest_parsed_sample_per_subscription()
    {
        await using var h = await CreateHarnessAsync();
        var key = $"t17-{Guid.NewGuid():N}";
        var older = DateTime.UtcNow.AddHours(-3);
        var newer = DateTime.UtcNow.AddHours(-2);
        var newestUnparsed = DateTime.UtcNow.AddHours(-1);
        await SeedSampleAsync(h.SessionId, h.AgentId, key, 40, older, SubscriptionUsageParseStatus.Parsed);
        await SeedSampleAsync(h.SessionId, h.AgentId, key, 10, newer, SubscriptionUsageParseStatus.Parsed);
        await SeedSampleAsync(h.SessionId, h.AgentId, key, remaining: null, newestUnparsed, SubscriptionUsageParseStatus.Unparsed);

        await using var db = CreateContext();
        var reader = new SubscriptionUsageReader(new Antiphon.Server.Infrastructure.Data.SubscriptionUsageSampleReader(db), TimeProvider.System);
        var snap = await reader.GetLatestAsync(AgentKind.Codex, key, CancellationToken.None);
        snap.ShouldNotBeNull();
        snap.RemainingPercent.ShouldBe(10);
        snap.ObservedAt.ShouldBe(newer, TimeSpan.FromSeconds(1));

        var all = await reader.GetLatestAsync(CancellationToken.None);
        all.ShouldContain(s => s.SubscriptionKey == key && s.RemainingPercent == 10);
        all.ShouldNotContain(s => s.SubscriptionKey == key && s.RemainingPercent == 40);
    }

    private static SubscriptionUsageMonitoringSettings FastSettings() => new()
    {
        Enabled = true,
        IntervalMinutes = 30,
        IncludeDegradedProviders = false,
        MinPollIntervalMinutes = 25,
        MaxSessionsPerSweep = 10,
        PerSessionTimeoutSeconds = 20,
        PanelTimeoutSeconds = 2,
        OverlaySettleMs = 0,
        ConsecutiveFailuresBeforeIncident = 3,
    };

    private static LocalCommandPoll CodexPoll() => new(
        AgentKind.Codex, "/status", [], OpensOverlay: false,
        OverlaySettleMs: 0, PanelTimeoutSeconds: 2);

    private static async Task SweepAsync(BridgeQueueHarness h, SubscriptionUsageMonitoringSettings settings)
    {
        var service = new SubscriptionUsageMonitorService(
            h.Provider.GetRequiredService<IServiceScopeFactory>(),
            h.Queue,
            h.Runtime,
            Options.Create(settings),
            TimeProvider.System,
            NullLogger<SubscriptionUsageMonitorService>.Instance);
        await service.SweepAsync(CancellationToken.None);
    }

    private static async Task SetKindAsync(Guid sessionId, AgentKind kind)
    {
        await using var db = CreateContext();
        await db.AgentSessions.Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, kind));
    }

    private static async Task SetStatusAsync(Guid sessionId, SessionStatus status)
    {
        await using var db = CreateContext();
        await db.AgentSessions.Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, status));
    }

    private static async Task<Guid> SeedRunningSessionAsync(BridgeQueueHarness h, AgentKind kind)
    {
        var sessionId = Guid.NewGuid();
        var cwd = Path.Combine(h.TempRoot, $"{kind}-{sessionId:N}");
        Directory.CreateDirectory(cwd);
        await using var db = CreateContext();
        var now = DateTime.UtcNow;
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = kind,
            Status = SessionStatus.Running,
            Cwd = cwd,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return sessionId;
    }

    private static async Task<List<SubscriptionUsageSample>> SamplesAsync(Guid sessionId)
    {
        await using var db = CreateContext();
        return await db.SubscriptionUsageSamples
            .Where(s => s.AgentSessionId == sessionId)
            .ToListAsync();
    }

    private static async Task SeedSampleAsync(
        Guid sessionId, Guid agentId, string key, double? remaining, DateTime observedAt,
        SubscriptionUsageParseStatus status)
    {
        await using var db = CreateContext();
        db.SubscriptionUsageSamples.Add(new SubscriptionUsageSample
        {
            Id = Guid.NewGuid(),
            Provider = AgentKind.Codex,
            SubscriptionKey = key,
            RemainingPercent = remaining,
            ObservedAt = observedAt,
            AgentId = agentId,
            AgentSessionId = sessionId,
            SourceCommand = "/status",
            ParseStatus = status,
            RawExcerpt = "seeded",
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> BindCardAsync(BridgeQueueHarness h)
    {
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var columnId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext();
        db.Projects.Add(new Project
        {
            Id = projectId,
            Name = $"usage-{cardId:N}",
            GitRepositoryUrl = "https://example.invalid/repo.git",
            BaseBranch = "master",
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Boards.Add(new Board
        {
            Id = boardId,
            ProjectId = projectId,
            Name = $"board-{cardId:N}",
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.BoardColumns.Add(new BoardColumn
        {
            Id = columnId,
            BoardId = boardId,
            StateKey = "in-progress",
            Name = "In Progress",
            ColumnOrder = 1,
            CardStatus = CardStatus.InProgress,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Cards.Add(new Card
        {
            Id = cardId,
            BoardId = boardId,
            BoardColumnId = columnId,
            Identifier = $"USAGE-{cardId.ToString("N")[..8]}",
            Title = "usage poll card",
            Description = "seeded",
            Status = CardStatus.InProgress,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.CardId, cardId));
        await db.Cards.Where(c => c.Id == cardId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerSessionId, h.SessionId));
        return cardId;
    }

    private static async Task CleanupCardAsync(Guid cardId)
    {
        await using var db = CreateContext();
        var card = await db.Cards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId);
        if (card is null)
            return;
        var boardId = card.BoardId;
        var columnId = card.BoardColumnId;
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).FirstAsync();
        await db.RunAttempts.Where(a => a.CardId == cardId).ExecuteDeleteAsync();
        await db.CardRevisions.Where(r => r.CardId == cardId).ExecuteDeleteAsync();
        await db.AgentSessions.Where(s => s.CardId == cardId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.CardId, (Guid?)null));
        await db.Cards.Where(c => c.Id == cardId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.CurrentWorktreeId, (Guid?)null));
        await db.Cards.Where(c => c.Id == cardId).ExecuteDeleteAsync();
        await db.BoardColumns.Where(c => c.Id == columnId).ExecuteDeleteAsync();
        await db.Boards.Where(b => b.Id == boardId).ExecuteDeleteAsync();
        await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
    }

    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        public int CreateCount;

        public IServiceScope CreateScope()
        {
            CreateCount++;
            throw new InvalidOperationException("scope should not be created when disabled");
        }
    }
}
