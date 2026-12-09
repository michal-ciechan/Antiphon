using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class HostIoWaitAttentionTests
{
    private const string Kind = "HostIoWaitSustained";
    private const string ServerHost = "server2";
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 8, 20, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions ServerJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;

    [Test]
    public async Task Sustained_40_percent_raises_one_attention_item()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 60, 40);
        (await scenario.ItemsAsync()).ShouldBeEmpty("+295s is short of a sustained episode");

        var boundary = host.Point(Start.AddMinutes(5), 40);
        await scenario.AppendAsync(host, [boundary]);
        var item = await scenario.OneItemAsync("61 committed host samples at 40% over 300 seconds");
        item.Title.ShouldContain(host.HostKey);
        item.Headline.ShouldContain("40.0%");
        item.Headline.ShouldContain("25%");
        item.Headline.ShouldContain("5 minutes");
        item.Headline.ShouldContain("since 2026-12-06 08:20:00 UTC");
        item.Severity.ShouldBe(AlertSeverity.Warning);
        ((int)item.Kind).ShouldBe(66);
        item.SinceUtc.ShouldBe(Start.UtcDateTime);
        item.Actions.ShouldBeEmpty();
        item.TaskId.ShouldBeNull();
        item.BoardId.ShouldBeNull();
        AssertAnchor(item, host, 1);

        var wire = JsonSerializer.SerializeToElement(item, ServerJson);
        wire.GetProperty("kind").GetString().ShouldBe(Kind);
        wire.GetProperty("conditionKey").GetString().ShouldBe(item.ConditionKey);
        (await scenario.ItemsAsync(AlertSeverity.Error)).ShouldBeEmpty("the feed severity floor applies");
        (await scenario.KindCountAsync()).ShouldBe(1);

        await scenario.SeriesAsync(host, 6, 46, scenario.Now.AddSeconds(5));
        var refreshed = await scenario.OneItemAsync("additional high input and a feed refresh");
        refreshed.ConditionKey.ShouldBe(item.ConditionKey);
        refreshed.SinceUtc.ShouldBe(item.SinceUtc);
        refreshed.Headline.ShouldContain("46.0%");
    }

    [Test]
    public async Task Single_spike_and_exact_threshold_do_not_raise()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;

        await scenario.SeriesAsync(host, 30, 10);
        await scenario.SeriesAsync(host, 1, 40, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 30, 10, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty("a single spike in ordinary telemetry");

        await scenario.SeriesAsync(host, 61, 25, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty("25% is the strict threshold, not a high reading");

        await scenario.SeriesAsync(host, 31, 40, scenario.Now.AddSeconds(5), spacingSeconds: 10);
        (await scenario.ItemsAsync()).ShouldBeEmpty("300 seconds without 61 distinct observations");

        await scenario.SeriesAsync(host, 1, 10, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 61, 40, scenario.Now.AddSeconds(5), spacingSeconds: 4);
        (await scenario.ItemsAsync()).ShouldBeEmpty("61 distinct observations without 300 elapsed seconds");
    }

    [Test]
    public async Task Sustained_recovery_clears_and_next_episode_has_new_identity()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 61, 40);
        var initial = await scenario.OneItemAsync("the episode must be active before exercising recovery");

        await scenario.SeriesAsync(host, 13, 15, scenario.Now.AddSeconds(5), spacingSeconds: 4);
        (await scenario.OneItemAsync("13 low observations over 48 seconds")).ConditionKey.ShouldBe(initial.ConditionKey);
        await scenario.SeriesAsync(host, 1, 20, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 7, 15, scenario.Now.AddSeconds(5), spacingSeconds: 10);
        (await scenario.OneItemAsync("60 seconds with only seven low observations")).ConditionKey.ShouldBe(initial.ConditionKey);
        await scenario.SeriesAsync(host, 1, 20, scenario.Now.AddSeconds(5));

        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        var recovering = await scenario.OneItemAsync("12 low observations over 55 seconds");
        recovering.ConditionKey.ShouldBe(initial.ConditionKey);
        recovering.Headline.ShouldContain("15.0% iowait");
        recovering.Headline.ShouldContain("60 seconds at or below 15%");
        await scenario.SeriesAsync(host, 1, 20, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        (await scenario.OneItemAsync("the dead-band reading restarted recovery")).ConditionKey.ShouldBe(initial.ConditionKey);
        await scenario.SeriesAsync(host, 1, 15, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty("13 new low observations span 60 seconds");
        (await scenario.KindCountAsync()).ShouldBe(0);

        var nextAnchor = host.Sequence + 1;
        var nextStart = scenario.Now.AddSeconds(5);
        await scenario.SeriesAsync(host, 61, 38, nextStart);
        var next = await scenario.OneItemAsync("a separate high window after confirmed recovery");
        next.ConditionKey.ShouldNotBe(initial.ConditionKey);
        next.SinceUtc.ShouldBe(nextStart.UtcDateTime);
        AssertAnchor(next, host, nextAnchor);
    }

    [Test]
    public async Task Delayed_ambiguous_sample_cannot_open_an_episode()
    {
        var edge = Start.AddMinutes(5);
        var competing = new Collector("runner-competitor", ServerHost);
        await using var scenario = new Scenario(competing.Binding(from: edge, to: edge.AddSeconds(5)));
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 60, 40);
        await scenario.ConsumeDelayedAsync(host, host.Point(edge, 40), edge.AddSeconds(6));

        (await scenario.ItemsAsync()).ShouldBeEmpty("the would-be 61st high sample was ambiguous when sampled");
    }

    [Test]
    public async Task Delayed_ambiguous_sample_cannot_clear_an_episode()
    {
        var edge = Start.AddSeconds(365);
        var competing = new Collector("runner-competitor", ServerHost);
        await using var scenario = new Scenario(competing.Binding(from: edge, to: edge.AddSeconds(5)));
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 61, 40);
        var active = await scenario.OneItemAsync("a complete high window before the competing binding starts");

        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        await scenario.ConsumeDelayedAsync(host, host.Point(edge, 15), edge.AddSeconds(6));

        (await scenario.OneItemAsync("the would-be 13th low sample was ambiguous when sampled")).ConditionKey
            .ShouldBe(active.ConditionKey);
    }

    [Test]
    public async Task Delayed_sample_cannot_open_an_episode_when_publication_is_ambiguous()
    {
        var edge = Start.AddMinutes(5);
        var competing = new Collector("runner-competitor", ServerHost);
        await using var scenario = new Scenario(competing.Binding(from: edge.AddSeconds(5)));
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 60, 40);
        await scenario.ConsumeDelayedAsync(host, host.Point(edge, 40), edge.AddSeconds(6));

        (await scenario.ItemsAsync()).ShouldBeEmpty("the 61st high sample lost sole authority before publication");
    }

    [Test]
    public async Task Authoritative_unknown_scope_marks_the_same_episode_unknown_immediately()
    {
        var secondary = new Collector("runner-secondary", ServerHost);
        await using var scenario = new Scenario(secondary.Binding(primary: false));
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 61, 40);
        var active = await scenario.OneItemAsync("the authoritative stream reported 40%");
        var lastHighAt = scenario.Now;

        await scenario.AppendAsync(secondary, [secondary.Point(lastHighAt.AddSeconds(1), 10) with
            { MetricScope = "unknown", HostLogicalCores = null }]);
        var unchanged = await scenario.OneItemAsync("unknown scope from a secondary must be ignored");
        unchanged.ConditionKey.ShouldBe(active.ConditionKey);
        unchanged.Headline.ShouldBe(active.Headline);

        await scenario.AppendAsync(host, [host.Point(lastHighAt.AddSeconds(5), 10) with
            { MetricScope = "unknown", HostLogicalCores = null }]);
        var unknown = await scenario.OneItemAsync("authoritative unknown scope preserves the open episode");
        unknown.ConditionKey.ShouldBe(active.ConditionKey);
        unknown.Headline.ShouldBe("Current iowait unknown. Last known 40.0% at 2026-12-06 08:25:00 UTC.");

        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        await scenario.AppendAsync(host, [host.Point(scenario.Now.AddSeconds(5), 10) with
            { MetricScope = "unknown", HostLogicalCores = null }]);
        (await scenario.OneItemAsync("an unknown-scope percentage cannot complete recovery")).ConditionKey
            .ShouldBe(active.ConditionKey);
        await scenario.SeriesAsync(host, 13, 15, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty("13 new authoritative low samples complete recovery");
    }

    [Test]
    public async Task Missing_stale_and_invalid_samples_never_raise_or_clear()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;
        scenario.Clock.Advance(TimeSpan.FromMinutes(10));
        await scenario.SeriesAsync(host, 61, 40, Start.AddMinutes(1));
        (await scenario.ItemsAsync()).ShouldBeEmpty("a complete but stale backlog");

        await scenario.SeriesAsync(host, 60, 40, scenario.Now.AddSeconds(5));
        var dropped = ++host.Sequence;
        var afterLoss = host.Point(scenario.Now.AddSeconds(10), 40);
        await scenario.AppendAsync(host, [afterLoss],
            gaps: [new(host.StoreId, host.BootId, dropped, dropped, "buffer-overrun")]);
        (await scenario.ItemsAsync()).ShouldBeEmpty("a reported missing sequence with only ten seconds between timestamps");

        await scenario.SeriesAsync(host, 1, 10, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 60, 40, scenario.Now.AddSeconds(5));
        await scenario.AppendAsync(host, [host.Point(scenario.Now.AddSeconds(11), 40)]);
        (await scenario.ItemsAsync()).ShouldBeEmpty("an 11-second gap despite consecutive identities");

        await scenario.SeriesAsync(host, 1, 10, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 60, 40, scenario.Now.AddSeconds(5), spacingSeconds: 6);
        await scenario.AppendAsync(host, [host.Point(scenario.Now, 40)]);
        (await scenario.ItemsAsync()).ShouldBeEmpty("a new sequence at the same timestamp cannot be the 61st point");

        await scenario.SeriesAsync(host, 1, 10, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 60, 40, scenario.Now.AddSeconds(5));
        var future = host.Point(scenario.Now.AddSeconds(5), 40);
        await scenario.AppendAsync(host, [future], moveClock: false);
        (await scenario.ItemsAsync()).ShouldBeEmpty("a future sample cannot be the 61st point");
        scenario.Clock.Advance(TimeSpan.FromMinutes(2));
        await scenario.SeriesAsync(host, 60, 40, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(host, 1, 101, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty("an out-of-range sample at the would-be raise boundary");

        await scenario.SeriesAsync(host, 61, 40, scenario.Now.AddSeconds(5));
        var active = await scenario.OneItemAsync("a genuinely fresh and complete window");
        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        var lastLowAt = scenario.Now;
        scenario.Clock.Advance(TimeSpan.FromSeconds(31));
        var stale = await scenario.OneItemAsync("missing samples must keep the active episode visible");
        AssertUnknown(stale, active, 15, lastLowAt);

        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        lastLowAt = scenario.Now;
        await scenario.SeriesAsync(host, 1, null, scenario.Now.AddSeconds(5));
        var unknown = await scenario.OneItemAsync("a null observation breaks recovery immediately");
        AssertUnknown(unknown, active, 15, lastLowAt);

        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        (await scenario.OneItemAsync("unknown evidence must have discarded the unfinished recovery")).ConditionKey
            .ShouldBe(active.ConditionKey);
        await scenario.SeriesAsync(host, 1, 15, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty("a complete fresh recovery still works");
    }

    [Test]
    public async Task Two_physical_hosts_qualify_independently()
    {
        await using var scenario = new Scenario();
        var server = scenario.Server;
        var peer = scenario.Peer;
        await scenario.SeriesAsync(scenario.Desktop, 61, null);
        await scenario.SeriesAsync(scenario.Temp, 61, 40, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(scenario.Disabled, 61, 40, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(scenario.Ambiguous, 61, 40, scenario.Now.AddSeconds(5));
        await scenario.SeriesAsync(server, 61, 40, scenario.Now.AddSeconds(5), metricScope: "unknown");
        (await scenario.ItemsAsync()).ShouldBeEmpty("unsupported, unbound, disabled, ambiguous and non-host telemetry");

        var origin = scenario.Now.AddSeconds(5);
        for (var elapsed = 0; elapsed < 300; elapsed += 25)
        {
            await scenario.SeriesAsync(server, 5, 40, origin.AddSeconds(elapsed));
            if (elapsed >= 25)
                await scenario.SeriesAsync(peer, 5, 42, origin.AddSeconds(elapsed));
        }
        (await scenario.ItemsAsync()).ShouldBeEmpty("neither host is qualified before its own boundary");

        await scenario.SeriesAsync(server, 5, 40, origin.AddSeconds(300));
        var first = await scenario.OneItemAsync("only the first host has qualified");
        first.Title.ShouldContain(server.HostKey);

        await scenario.SeriesAsync(peer, 5, 42, origin.AddSeconds(300));
        await scenario.SeriesAsync(peer, 1, 42, origin.AddSeconds(325));
        var both = await scenario.ItemsAsync();
        both.Length.ShouldBe(2);
        var other = both.Single(item => item.Title.Contains(peer.HostKey, StringComparison.Ordinal));
        other.ConditionKey.ShouldNotBe(first.ConditionKey);
        AssertAnchor(other, peer, 1);

        await scenario.SeriesAsync(scenario.Temp, 61, 40, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).Select(item => item.ConditionKey)
            .ShouldBe([first.ConditionKey, other.ConditionKey], ignoreOrder: true);
        await scenario.SeriesAsync(server, 13, 15, scenario.Now.AddSeconds(5));
        (await scenario.OneItemAsync("only the host that recovered disappears")).ConditionKey
            .ShouldBe(other.ConditionKey);
    }

    [Test]
    public async Task Runner_restart_resets_streaks_and_retains_active_identity()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 60, 40);
        host.Reboot();
        var newBootStart = scenario.Now.AddSeconds(5);
        await scenario.SeriesAsync(host, 60, 40, newBootStart);
        (await scenario.ItemsAsync()).ShouldBeEmpty("pending high samples cannot bridge a runner boot");

        await scenario.SeriesAsync(host, 1, 40, scenario.Now.AddSeconds(5));
        var active = await scenario.OneItemAsync("one complete window on the new runner boot");
        active.SinceUtc.ShouldBe(newBootStart.UtcDateTime);
        AssertAnchor(active, host, 1);

        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        var lastLowAt = scenario.Now;
        host.Reboot();
        await scenario.SeriesAsync(host, 1, null, scenario.Now.AddSeconds(5));
        AssertUnknown(await scenario.OneItemAsync("the next boot's first delta is unknown"), active, 15, lastLowAt);
        await scenario.SeriesAsync(host, 12, 15, scenario.Now.AddSeconds(5));
        (await scenario.OneItemAsync("the new boot needs a full recovery window")).ConditionKey
            .ShouldBe(active.ConditionKey);
        await scenario.SeriesAsync(host, 1, 15, scenario.Now.AddSeconds(5));
        (await scenario.ItemsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Server_restart_requires_new_evidence_without_replaying_an_episode()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 60, 40);
        var lastPage = await scenario.AppendAsync(host, [host.Point(scenario.Now.AddSeconds(5), 40)]);
        var original = await scenario.OneItemAsync("the old server has an active episode");

        scenario.Clock.Advance(TimeSpan.FromSeconds(10));
        await scenario.RestartServerAsync();
        await scenario.ReplayAsync(lastPage);
        (await scenario.ItemsAsync()).ShouldBeEmpty("a server reset drops the projection and replay adds no new evidence");

        // The next new identity was collected while the server was down, within the freshness limit.
        await scenario.AppendAsync(host, [host.Point(scenario.Now.AddSeconds(-5), 40)]);
        var afterStart = scenario.Now.AddSeconds(5);
        await scenario.SeriesAsync(host, 60, 40, afterStart);
        (await scenario.ItemsAsync()).ShouldBeEmpty("a fresh-at-ingest pre-start point cannot complete the new window");
        await scenario.SeriesAsync(host, 1, 40, scenario.Now.AddSeconds(5));
        var next = await scenario.OneItemAsync("only post-start samples qualify");
        next.SinceUtc.ShouldBe(afterStart.UtcDateTime);
        next.ConditionKey.ShouldNotBe(original.ConditionKey);
        AssertAnchor(next, host, 63);
    }

    [Test]
    public async Task Failed_commit_and_replayed_samples_do_not_advance_the_window()
    {
        await using var scenario = new Scenario();
        var host = scenario.Server;
        await scenario.SeriesAsync(host, 31, 40, spacingSeconds: 9);
        // Repeat one durable sample inside its page and then replay that page.
        var overlap = host.Point(Start.AddSeconds(280), 40);
        var overlappingPage = await scenario.AppendAsync(host, [overlap, overlap]);
        await scenario.ReplayAsync(overlappingPage);
        await scenario.SeriesAsync(host, 28, 40, Start.AddSeconds(281), spacingSeconds: 1);
        (await scenario.ItemsAsync()).ShouldBeEmpty("only 60 durable samples despite repeated input");

        var edge = host.Point(Start.AddSeconds(318), 40);
        var cursor = scenario.Cursor(host);
        scenario.Commit.FailNext = true;
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => scenario.AppendAsync(host, [edge]));
        failure.Message.ShouldBe("test commit refused");
        scenario.Cursor(host).ShouldBe(cursor);
        scenario.Store.Samples.Snapshot().Count.ShouldBe(60);
        (await scenario.ItemsAsync()).ShouldBeEmpty("the sample that would complete the episode rolled back");

        var committed = await scenario.AppendAsync(host, [edge]);
        await scenario.ReplayAsync(committed);
        var item = await scenario.OneItemAsync("the successful retry crosses the window exactly once");
        AssertAnchor(item, host, 1);
    }

    private static void AssertAnchor(AttentionItemDto item, Collector host, long sequence)
    {
        var key = item.ConditionKey.ShouldNotBeNull();
        key.ShouldContain(host.HostKey);
        key.Replace("-", "", StringComparison.Ordinal).ShouldContain(host.StoreId.ToString("N"), Case.Insensitive);
        key.Replace("-", "", StringComparison.Ordinal).ShouldContain(host.BootId.ToString("N"), Case.Insensitive);
        // Allow the production key to choose separators, but pin the sequence as a complete component.
        key.Split([':', '/', '.', '-']).ShouldContain(sequence.ToString(CultureInfo.InvariantCulture));
    }

    private static void AssertUnknown(AttentionItemDto unknown, AttentionItemDto active, double last, DateTimeOffset at)
    {
        unknown.ConditionKey.ShouldBe(active.ConditionKey);
        unknown.SinceUtc.ShouldBe(active.SinceUtc);
        unknown.Headline.ShouldContain("Current iowait unknown", Case.Insensitive);
        var copy = unknown.Headline + " " + unknown.Evidence;
        copy.ShouldContain(last.ToString("F1", CultureInfo.InvariantCulture) + "%");
        copy.ShouldContain(at.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private ServiceProvider _services;
        private readonly InMemoryUnitOfWork _unit;
        private readonly HostLoadBinding[] _additionalBindings;
        public FakeTimeProvider Clock { get; } = new(Start.AddSeconds(-1));
        public HostLoadIngestUnitTests.IngestStore Store { get; }
        public CommitBoundary Commit { get; }
        public Collector Server { get; } = new("runner-server2", ServerHost);
        public Collector Peer { get; } = new("runner-peer", "peer-host");
        public Collector Desktop { get; } = new("desktop", "desktop");
        public Collector Temp { get; } = new("runner-temp", "server2");
        public Collector Disabled { get; } = new("runner-disabled", "disabled-host");
        public Collector Ambiguous { get; } = new("runner-conflict", "ambiguous-host");
        private Collector OverlappingPrimary { get; } = new("runner-overlap", "ambiguous-host");
        public DateTimeOffset Now => Clock.GetUtcNow();

        public Scenario(params HostLoadBinding[] additionalBindings)
        {
            _additionalBindings = additionalBindings;
            _unit = new InMemoryDatabase().OpenUnitOfWork();
            Store = new(_unit);
            Commit = new(_unit);
            _services = CreateServer();
        }

        private ServiceProvider CreateServer()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostLoadHistory:IoWaitAttentionHosts:0"] = Server.HostKey,
                ["HostLoadHistory:IoWaitAttentionHosts:1"] = Peer.HostKey,
                ["HostLoadHistory:IoWaitAttentionHosts:2"] = Ambiguous.HostKey,
            }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<IHostLoadIngestStore>(Store);
            services.AddSingleton<IUnitOfWork>(Commit);
            services.AddSingleton<IAdvisoryLocks>(new InMemoryAdvisoryLocks(_unit));
            var runner = new AttentionServiceTests.FakeRunnerClient();
            services.AddSingleton<ISessionRunnerClient>(runner);
            services.AddSingleton<ISessionRunnerDirectory>(new SingleRunnerDirectory(runner));
            services.AddLogging();
            services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions()));
            services.AddScoped<IAttentionStore, AttentionStore>();
            services.AddScoped<AttentionService>();
            services.AddHostLoadHistory(configuration);
            services.Configure<PhoneHomeRunnerSettings>(settings => settings.Enabled = false);
            services.Configure<HostLoadHistorySettings>(settings => settings.Bindings =
                [Server.Binding(), Peer.Binding(), Disabled.Binding(), Ambiguous.Binding(), OverlappingPrimary.Binding(),
                    .. _additionalBindings]);
            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
                _ = scope.ServiceProvider.GetRequiredService<HostLoadIngestService>();
            return provider;
        }

        public async Task RestartServerAsync()
        {
            await _services.DisposeAsync();
            _services = CreateServer();
        }

        public async ValueTask DisposeAsync() => await _services.DisposeAsync();

        public string? Cursor(Collector collector) =>
            Store.Cursors.Snapshot().SingleOrDefault(cursor => cursor.RunnerId == collector.RunnerId)?.Cursor;

        public async Task ConsumeDelayedAsync(Collector collector, HostLoadSample point, DateTimeOffset consumedAt)
        {
            var pump = _services.GetRequiredService<HostLoadIngestPump>();
            var next = $"{point.Source.BootId:N}-{point.Source.Sequence}";
            var page = new HostLoadHistoryPage(1, point.Source, [point], [], next, false, true);
            Clock.SetUtcNow(point.SampledAt);
            pump.TryEnqueue(new HostLoadIngestBatch(collector.RunnerId, Cursor(collector), page)).ShouldBeTrue();
            Clock.SetUtcNow(consumedAt);
            var receipt = await pump.ProcessOneAsync(Ct);
            receipt.Inserted.ShouldBe(1);
            receipt.CommittedCursor.ShouldBe(next);
        }

        public async Task SeriesAsync(Collector collector, int count, double? value, DateTimeOffset? firstAt = null,
            int spacingSeconds = 5, string metricScope = "host")
        {
            var at = firstAt ?? Start;
            // Model a polling catch-up page while keeping its oldest sample fresh.
            var pageSize = Math.Min(6, 30 / spacingSeconds + 1);
            for (var offset = 0; offset < count; offset += pageSize)
            {
                var page = Enumerable.Range(offset, Math.Min(pageSize, count - offset))
                    .Select(i => collector.Point(at.AddSeconds(i * spacingSeconds), value) with { MetricScope = metricScope })
                    .ToArray();
                await AppendAsync(collector, page);
            }
        }

        public async Task<HostLoadIngestBatch> AppendAsync(Collector collector, HostLoadSample[] points,
            bool moveClock = true, HostLoadGap[]? gaps = null)
        {
            var latest = points.Max(point => point.SampledAt);
            if (moveClock && latest > Now)
                Clock.SetUtcNow(latest);
            var source = points[^1].Source;
            // Ingest receives the runner's cursor as opaque text.
            var next = $"{source.BootId:N}-{source.Sequence}";
            var batch = new HostLoadIngestBatch(collector.RunnerId, Cursor(collector),
                new HostLoadHistoryPage(1, source, points, gaps ?? [], next, false, true));
            var receipt = await IngestAsync(batch);
            receipt.Inserted.ShouldBe(points.Select(point => point.Source).Distinct().Count());
            receipt.CommittedCursor.ShouldBe(next);
            return batch;
        }

        public async Task ReplayAsync(HostLoadIngestBatch batch)
        {
            var receipt = await IngestAsync(batch);
            receipt.Inserted.ShouldBe(0);
            receipt.Duplicates.ShouldBe(batch.Page.Samples.Select(point => point.Source).Distinct().Count());
            receipt.CommittedCursor.ShouldBe(batch.Page.NextCursor);
        }

        private async Task<HostLoadIngestReceipt> IngestAsync(HostLoadIngestBatch batch)
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<HostLoadIngestService>().IngestAsync(batch, Ct);
        }

        public async Task<AttentionItemDto[]> ItemsAsync(AlertSeverity? minSeverity = null)
        {
            await using var scope = _services.CreateAsyncScope();
            var feed = await scope.ServiceProvider.GetRequiredService<AttentionService>()
                .GetAsync(Ct, includeProgressProbe: false, minSeverity: minSeverity);
            return feed.Items.Where(item => item.Kind.ToString() == Kind).ToArray();
        }

        public async Task<AttentionItemDto> OneItemAsync(string because)
        {
            var items = await ItemsAsync();
            items.Length.ShouldBe(1, $"{because}: expected exactly one {Kind} Attention item");
            return items[0];
        }

        public async Task<int> KindCountAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            var feed = await scope.ServiceProvider.GetRequiredService<AttentionService>()
                .GetAsync(Ct, includeProgressProbe: false, minSeverity: AlertSeverity.Error);
            return feed.KindCounts.ShouldNotBeNull().Where(entry => entry.Kind.ToString() == Kind).Sum(entry => entry.Count);
        }
    }

    private sealed class Collector(string runnerId, string hostKey)
    {
        public string RunnerId { get; } = runnerId;
        public string HostKey { get; } = hostKey;
        public Guid StoreId { get; } = Guid.NewGuid();
        public Guid BootId { get; private set; } = Guid.NewGuid();
        public Guid Epoch { get; } = Guid.NewGuid();
        public long Sequence { get; set; }

        public HostLoadBinding Binding(DateTimeOffset? from = null, DateTimeOffset? to = null, bool primary = true) => new()
        {
            RunnerId = RunnerId, PhysicalHostKey = HostKey, SourceEpoch = Epoch,
            From = from ?? Start.AddDays(-1), To = to, Primary = primary,
        };

        public HostLoadSample Point(DateTimeOffset at, double? value) => new()
        {
            Source = new HostLoadSource(RunnerId, StoreId, BootId, ++Sequence),
            SampledAt = at,
            PhysicalHostKey = HostKey,
            BindingRevision = 1,
            SourceEpoch = Epoch,
            MetricScope = "host",
            HostLogicalCores = 24,
            CpuPercent = 36,
            IoWaitPercent = value,
        };

        public void Reboot()
        {
            BootId = Guid.NewGuid();
            Sequence = 0;
        }
    }

    private sealed class CommitBoundary(InMemoryUnitOfWork unit) : IUnitOfWork
    {
        public bool FailNext { get; set; }
        public bool InTransaction => unit.InTransaction;

        public async Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null,
            bool joinExisting = true) => new Scope(this, await unit.BeginAsync(ct, isolation, joinExisting));

        public Task SaveAsync(CancellationToken ct) => unit.SaveAsync(ct);
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            unit.TrySaveAsync(ct, captureConcurrencyConflict);
        public void Discard() => unit.Discard();

        private sealed class Scope(CommitBoundary boundary, ITransactionScope transaction) : ITransactionScope
        {
            public bool Owned => transaction.Owned;
            public Task CommitAsync(CancellationToken ct)
            {
                if (!boundary.FailNext)
                    return transaction.CommitAsync(ct);
                boundary.FailNext = false;
                throw new InvalidOperationException("test commit refused");
            }

            public Task RollbackAsync(CancellationToken ct) => transaction.RollbackAsync(ct);
            public ValueTask DisposeAsync() => transaction.DisposeAsync();
        }
    }
}
