using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0271: the master CI sweep keeps one attention row while the latest finished master CI run is red.
/// A scripted fake reader stands in for gh; no test makes a GitHub call. One case reads the feed from the test DB.
/// </summary>
[Category("Integration")]
public sealed class MasterCiAttentionTests
{
    private const string Repository = "github.com/acme/widgets";
    private const long WorkflowId = 4242;
    private const string RedSha = "aaaaaaaaaaaabbbbbbbbbbbbccccccccccccdddd";
    private const string GreenSha = "1111111111112222222222223333333333334444";

    /// <summary>A red run raises one Error row naming the run, the commit and its page; reading the same run
    /// again keeps that one row; a newer green run clears it.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task Confirmed_red_is_projected_once_and_newer_success_clears_it(CancellationToken ct)
    {
        var (sweep, reader, _, _) = Create();

        reader.Next(Observed(Run(10, 1, MasterCiConclusion.Failure, RedSha)));
        await sweep.RunAsync(ct);
        reader.Next(Observed(Run(10, 1, MasterCiConclusion.Failure, RedSha)));
        await sweep.RunAsync(ct);

        var row = sweep.Attention().ShouldHaveSingleItem();
        row.Kind.ShouldBe(AttentionKind.MasterCiFailed);
        row.Severity.ShouldBe(AlertSeverity.Error);
        row.ConditionKey.ShouldBe($"master-ci:{Repository}:{WorkflowId}:master");
        row.Title.ShouldContain("#10");
        row.Headline.ShouldContain(RedSha[..12]);
        row.Headline.ShouldContain("failure");
        row.Headline.ShouldContain("https://github.com/acme/widgets/actions/runs/1010");
        row.Evidence.ShouldContain("sha=" + RedSha);
        row.Actions.ShouldBeEmpty();
        row.TaskId.ShouldBeNull();

        reader.Next(Observed(Run(11, 1, MasterCiConclusion.Success, GreenSha)));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldBeEmpty();
        reader.Calls.ShouldBe(3);
    }

    /// <summary>A cancelled or still-running latest run (no conclusive run in the window) and an older run's
    /// late result change nothing; a timed-out run is red too and keeps the episode start.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task Pending_cancelled_or_older_runs_change_nothing(CancellationToken ct)
    {
        var (sweep, reader, _, _) = Create();
        reader.Next(new MasterCiReadResult(MasterCiReadOutcome.NoConclusiveRun));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldBeEmpty();

        var first = Run(20, 1, MasterCiConclusion.Failure, RedSha);
        reader.Next(Observed(first));
        await sweep.RunAsync(ct);
        reader.Next(new MasterCiReadResult(MasterCiReadOutcome.NoConclusiveRun));
        await sweep.RunAsync(ct);
        reader.Next(Observed(Run(19, 3, MasterCiConclusion.Success, GreenSha)));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldHaveSingleItem().Title.ShouldContain("#20");

        reader.Next(Observed(Run(21, 1, MasterCiConclusion.TimedOut, GreenSha)));
        await sweep.RunAsync(ct);
        var row = sweep.Attention().ShouldHaveSingleItem();
        row.Title.ShouldContain("#21");
        row.Headline.ShouldContain("timed_out");
        row.SinceUtc.ShouldBe(first.UpdatedAt.UtcDateTime);
    }

    /// <summary>A successful rerun (higher attempt) of the same red run clears it.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task Successful_rerun_of_the_red_run_clears_it(CancellationToken ct)
    {
        var (sweep, reader, _, _) = Create();
        reader.Next(Observed(Run(30, 1, MasterCiConclusion.StartupFailure, RedSha)));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldHaveSingleItem();

        reader.Next(Observed(Run(30, 2, MasterCiConclusion.Success, RedSha)));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldBeEmpty();
    }

    /// <summary>A failed or signed-out read is neither green nor red: the red row stays, says it could not be
    /// re-read, and the log says so once per unreadable streak. A first read that fails raises nothing.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task Unreadable_github_keeps_the_last_state_and_logs_once(CancellationToken ct)
    {
        var (sweep, reader, log, clock) = Create();
        reader.Next(new MasterCiReadResult(MasterCiReadOutcome.CredentialUnavailable));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldBeEmpty();
        log.Warnings.ShouldBe(1);

        reader.Next(Observed(Run(40, 1, MasterCiConclusion.Failure, RedSha)));
        await sweep.RunAsync(ct);
        var verified = clock.GetUtcNow();
        foreach (var outcome in new[] { MasterCiReadOutcome.CredentialUnavailable, MasterCiReadOutcome.RateLimited, MasterCiReadOutcome.CommandFailed })
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            reader.Next(new MasterCiReadResult(outcome));
            await sweep.RunAsync(ct);
        }

        log.Warnings.ShouldBe(2);
        var row = sweep.Attention().ShouldHaveSingleItem();
        row.Title.ShouldContain("#40");
        row.Headline.ShouldContain("could not be read");
        row.Evidence.ShouldContain("read=CommandFailed");
        row.Evidence.ShouldContain($"lastReadAt={verified:O}");

        reader.Next(Observed(Run(41, 1, MasterCiConclusion.Success, GreenSha)));
        await sweep.RunAsync(ct);
        sweep.Attention().ShouldBeEmpty();
        log.Warnings.ShouldBe(2);
    }

    /// <summary>No repository configured: the job is removed, the sweep never reads and shows nothing.
    /// Configured: the five-minute job is registered.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task No_repository_configured_is_off(CancellationToken ct)
    {
        var (sweep, reader, _, _) = Create(new MasterCiSweepSettings());
        reader.Next(Observed(Run(50, 1, MasterCiConclusion.Failure, RedSha)));
        await sweep.RunAsync(ct);
        reader.Calls.ShouldBe(0);
        sweep.Attention().ShouldBeEmpty();

        var storage = new InMemoryStorage(HangfireConfiguration.CreateStorageOptions(new HangfireSettings()));
        var manager = new RecurringJobManager(storage);
        HangfireConfiguration.RegisterMasterCiSweepJob(manager, Configured());
        using (var on = storage.GetConnection())
        {
            var job = on.GetRecurringJobs().ShouldHaveSingleItem();
            job.Id.ShouldBe("antiphon:master-ci-sweep");
            job.Cron.ShouldBe("*/5 * * * *");
        }

        HangfireConfiguration.RegisterMasterCiSweepJob(manager, new MasterCiSweepSettings());
        using var off = storage.GetConnection();
        off.GetRecurringJobs().ShouldBeEmpty();
    }

    /// <summary>The real Attention feed carries the sweep's row when the sweep is registered.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task Attention_feed_carries_the_master_ci_row(CancellationToken ct)
    {
        var reader = new ScriptedReader();
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISessionRunnerClient>(new AttentionServiceFixture.FakeRunnerClient());
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions()));
        services.AddScoped<IAttentionStore, AttentionStore>();
        services.AddScoped<AttentionService>();
        services.AddSingleton(Options.Create(Configured()));
        services.AddSingleton<IMasterCiRunReader>(reader);
        services.AddSingleton<MasterCiSweep>();
        await using var provider = services.BuildServiceProvider();
        reader.Next(Observed(Run(60, 1, MasterCiConclusion.Failure, RedSha)));
        await provider.GetRequiredService<MasterCiSweep>().RunAsync(ct);

        await using var scope = provider.CreateAsyncScope();
        var feed = await scope.ServiceProvider.GetRequiredService<AttentionService>()
            .GetAsync(ct, includeProgressProbe: false);

        feed.Items.Where(item => item.Kind == AttentionKind.MasterCiFailed)
            .ShouldHaveSingleItem().ConditionKey.ShouldBe($"master-ci:{Repository}:{WorkflowId}:master");
        reader.Calls.ShouldBe(1);
    }

    private static MasterCiSweepSettings Configured() => new() { Repository = Repository, WorkflowId = WorkflowId };

    private static (MasterCiSweep, ScriptedReader, CountingLogger, FakeTimeProvider) Create(MasterCiSweepSettings? settings = null)
    {
        var reader = new ScriptedReader();
        var log = new CountingLogger();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero));
        return (new MasterCiSweep(reader, Options.Create(settings ?? Configured()), clock, log), reader, log, clock);
    }

    private static MasterCiReadResult Observed(MasterCiRun run) => new(MasterCiReadOutcome.Observed, run);

    private static MasterCiRun Run(long number, int attempt, MasterCiConclusion conclusion, string sha) =>
        new(1000 + number, number, attempt, sha, conclusion,
            new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero).AddMinutes(number * 10 + attempt),
            new Uri($"https://github.com/acme/widgets/actions/runs/{1000 + number}"));

    private sealed class ScriptedReader : IMasterCiRunReader
    {
        private MasterCiReadResult _next = new(MasterCiReadOutcome.NoConclusiveRun);

        public int Calls { get; private set; }

        public void Next(MasterCiReadResult result) => _next = result;

        public Task<MasterCiReadResult> ReadAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_next);
        }
    }

    private sealed class CountingLogger : ILogger<MasterCiSweep>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings++;
        }
    }
}
