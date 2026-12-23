using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Antiphon.Checkpoints.LifecycleHost;

/// <summary>
/// The shipped executor entry in a real process, on a clock that runs at real speed until the parent creates the
/// <c>C1734_CLOCK_JUMP_FILE</c> file and then jumps <c>C1734_CLOCK_JUMP_SECONDS</c> once. A parent can so reach a row or
/// build deadline of whole minutes as soon as it has seen the child run, through the same timers and teardown.
/// </summary>
public sealed class ClockJumpExecutorTests
{
    [Test]
    public async Task execute()
    {
        var args = JsonSerializer.Deserialize<string[]>(Required("C1734_EXECUTOR_ARGS"))!;
        var trigger = Required("C1734_CLOCK_JUMP_FILE");
        var jump = TimeSpan.FromSeconds(int.Parse(Required("C1734_CLOCK_JUMP_SECONDS"), CultureInfo.InvariantCulture));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var stop = new CancellationTokenSource();
        var clock = Task.Run(async () =>
        {
            var last = Stopwatch.GetTimestamp();
            var jumped = false;
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(20);
                var now = Stopwatch.GetTimestamp();
                time.Advance(Stopwatch.GetElapsedTime(last, now));
                last = now;
                if (jumped || !File.Exists(trigger)) continue;
                jumped = true;
                time.Advance(jump);
            }
        });
        int exit;
        try
        {
            exit = await Antiphon.Checkpoints.Program.MainAsync(args, runtimeFactory: token =>
                new CheckpointApp.Runtime { CancellationToken = token, TimeProvider = time });
        }
        finally
        {
            stop.Cancel();
            await clock;
        }
        // The parent asserts the executor's own exit, which a test result cannot carry.
        Environment.Exit(exit);
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("missing " + name);
}
