using System.Reflection;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

[Category("Unit")]
public sealed class QueueTestClockGuardTests
{
    [Test]
    [Timeout(10_000)]
    public async Task Queue_clock_rejects_frozen_clock_before_attachment()
    {
        BridgeQueueHarness? harness = null;
        InvalidOperationException? error = null;
        try
        {
            harness = await BridgeQueueHarness.CreateAsync(AttachmentOptions with
            {
                TimeProvider = new FrozenClock()
            });
        }
        catch (InvalidOperationException exception)
        {
            error = exception;
        }
        finally
        {
            if (harness is not null)
                await BridgeQueueHarness.TempRootCleanup.FinishAsync(
                    harness.TempRoot, preserveDatabase: false, () => harness.DisposeAsync().AsTask());
        }

        await Assert.That(error?.Message ?? "BridgeQueueHarness accepted the frozen clock.")
            .Contains("BridgeQueueHarness cannot use FrozenClock");
    }

    [Test]
    public async Task Queue_clock_accepts_system_and_system_backed_scaled_clocks()
    {
        var scaled = QueueTestClock.Advancing(speed: 2, start: DateTimeOffset.UnixEpoch);
        foreach (var options in new[] { AttachmentOptions, AttachmentOptions with { TimeProvider = scaled } })
        {
            await using var harness = await OpenAttachmentAsync(options);
            var expected = options.TimeProvider ?? TimeProvider.System;
            BoundQueueClock(harness).ShouldBeSameAs(expected);
            harness.Provider.GetRequiredService<TimeProvider>().ShouldBeSameAs(expected);
        }

        await using var speedHarness = await OpenAttachmentAsync(AttachmentOptions with { ClockSpeed = 2 });
        BoundQueueClock(speedHarness).ShouldBeOfType<ScaledTimeProvider>().UsesSystemClock.ShouldBeTrue();
    }

    [Test]
    public async Task Queue_clock_rejects_scaled_clock_backed_by_frozen_time()
    {
        var clock = new ScaledTimeProvider(2, source: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var options = new BridgeQueueHarness.HarnessOptions
        {
            TimeProvider = clock,
            ConfigureServices = _ => throw new Exception("Admission must precede service setup.")
        };

        var error = await RefusalAsync(options);
        error.Message.ShouldContain("BridgeQueueHarness cannot use ScaledTimeProvider");
    }

    [Test]
    public async Task Queue_clock_refuses_final_di_replacement_before_startup()
    {
        await RefuseClockReplacementAsync(scratchRoot =>
        {
            scratchRoot.ShouldNotBeNull();
            Directory.Exists(scratchRoot).ShouldBeFalse();
        });
    }

    [Test]
    public async Task Queue_clock_refusal_preserves_preexisting_session_log_parent()
    {
        var ownedRoot = Directory.CreateTempSubdirectory("c0280-session-logs-");
        var sentinel = Path.Combine(ownedRoot.FullName, "sentinel");
        const string contents = "Keep these session logs.";
        try
        {
            File.WriteAllText(sentinel, contents);
            await RefuseClockReplacementAsync(
                scratchRoot => scratchRoot.ShouldBe(ownedRoot.FullName),
                Path.Combine(ownedRoot.FullName, "session-logs"));

            File.Exists(sentinel).ShouldBeTrue("Clock refusal must preserve the existing session-log parent.");
            File.ReadAllText(sentinel).ShouldBe(contents);
        }
        finally
        {
            if (Directory.Exists(ownedRoot.FullName))
                ownedRoot.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Queue_clock_rejects_incomplete_attachment_before_allocating_or_starting_worker()
    {
        string? scratchRoot = null;
        IAsyncDisposable? workerProvider = null;
        var options = AttachmentOptions with
        {
            AttachAgentId = null,
            StartRuntimeActions = true,
            ConfigureServices = services =>
            {
                scratchRoot = Path.GetDirectoryName(SessionSettings(services).SessionLogPath);
                // Observe the worker startup request before the worker can be constructed.
                services.AddSingleton<SessionRuntimeActionCoordinator>(sp =>
                {
                    workerProvider = (IAsyncDisposable)sp;
                    throw new InvalidOperationException("Runtime-action worker activation was requested.");
                });
            }
        };

        try
        {
            var error = await RefusalAsync(options);
            var scratchDirectoryExists = Directory.Exists(scratchRoot);
            var workerActivationRequested = workerProvider is not null;
            (scratchDirectoryExists, workerActivationRequested).ShouldBe((false, false),
                "Incomplete attachment must leave no scratch directory and request no runtime-action worker.");
            error.Message.ShouldBe("AttachSessionId requires AttachAgentId.");
        }
        finally
        {
            if (workerProvider is not null)
                await workerProvider.DisposeAsync();
        }
    }

    private static async Task RefuseClockReplacementAsync(Action<string?> inspectLogParent, string? logPath = null)
    {
        string? scratchRoot = null;
        var options = AttachmentOptions with
        {
            StartRuntimeActions = true,
            ConfigureServices = services =>
            {
                var settings = SessionSettings(services);
                if (logPath is not null)
                    settings.SessionLogPath = logPath;
                scratchRoot = Path.GetDirectoryName(settings.SessionLogPath);
                services.AddSingleton<TimeProvider>(_ => throw new Exception("Clock factory must never run."));
            }
        };

        try
        {
            var error = await RefusalAsync(options);
            error.Message.ShouldContain("BridgeQueueHarness.ConfigureServices cannot replace the unkeyed TimeProvider");
            inspectLogParent(scratchRoot);
        }
        finally
        {
            if (scratchRoot is not null)
                await BridgeQueueHarness.TempRootCleanup.FinishAsync(
                    scratchRoot, preserveDatabase: false, () => Task.CompletedTask);
        }
    }

    private static AgentSessionSettings SessionSettings(IServiceCollection services) =>
        ((IOptions<AgentSessionSettings>)services
            .Last(d => d.ServiceType == typeof(IOptions<AgentSessionSettings>)).ImplementationInstance!).Value;

    [Test]
    public async Task Queue_clock_without_queue_timers_preserves_exact_reads_and_refuses_timers()
    {
        const string reason = "Read a receipt timestamp exactly.";
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var harness = await OpenAttachmentAsync(AttachmentOptions with
        {
            TimeProvider = clock,
            QueueClockOptIn = QueueTestClock.WithoutQueueTimers(reason)
        });
        var queueClock = BoundQueueClock(harness);
        clock.Advance(TimeSpan.FromSeconds(13));
        queueClock.GetUtcNow().ShouldBe(DateTimeOffset.UnixEpoch.AddSeconds(13));
        queueClock.GetTimestamp().ShouldBe(clock.GetTimestamp());
        queueClock.TimestampFrequency.ShouldBe(clock.TimestampFrequency);
        harness.Provider.GetRequiredService<TimeProvider>().ShouldBeSameAs(clock);

        var error = Should.Throw<InvalidOperationException>(() =>
        {
            using var timer = queueClock.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        });
        error.Message.ShouldContain("BridgeQueueHarness tried to create a queue timer under WithoutQueueTimers");
        error.Message.ShouldContain(reason);
    }

    [Test]
    public async Task Queue_clock_preserves_clock_speed_exclusivity()
    {
        var options = AttachmentOptions with { ClockSpeed = 2, TimeProvider = TimeProvider.System };
        var error = await RefusalAsync(options);
        error.Message.ShouldContain("HarnessOptions.ClockSpeed and TimeProvider are mutually exclusive");
    }

    private static Task<InvalidOperationException> RefusalAsync(BridgeQueueHarness.HarnessOptions options) =>
        Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var harness = await OpenAttachmentAsync(options);
        });

    private static TimeProvider BoundQueueClock(BridgeQueueHarness harness) =>
        (TimeProvider)typeof(SessionMessageQueueService)
            .GetField("_timeProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(harness.Queue)!;

    private static async Task<BridgeQueueHarness> OpenAttachmentAsync(BridgeQueueHarness.HarnessOptions options)
    {
        var harness = await BridgeQueueHarness.CreateAsync(options);
        // These synthetic attachments never touch the store or create any children.
        await BridgeQueueHarness.TempRootCleanup.FinishAsync(
            harness.TempRoot, preserveDatabase: false, () => Task.CompletedTask);
        return harness;
    }

    private static BridgeQueueHarness.HarnessOptions AttachmentOptions => new()
    {
        AttachSessionId = Guid.NewGuid(),
        AttachAgentId = Guid.NewGuid(),
        ConnectionString = "Host=127.0.0.1;Port=1;Database=unused",
        PreserveDatabaseOnDispose = true,
        ClaudeDialogObservation = false,
        StartRuntimeActions = false
    };

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
