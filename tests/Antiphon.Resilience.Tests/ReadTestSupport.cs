using System.Net;
using System.Net.Sockets;
using System.Text;
using Antiphon.Resilience;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure.Resilience;

internal static class ReadTestSupport
{
    public static CancellationToken TestToken => TestContext.Current!.Execution.CancellationToken;

    public static async Task<Exception?> ErrorAsync(Task work)
    {
        try { await work; return null; }
        catch (Exception error) { return error; }
    }

    // A terminal result (including a pre-fix failure) can beat the expected retry.
    public static async Task<ControlledTimeProvider.TimerEvent?> DelayAsync(
        ControlledTimeProvider clock, int after, Task work, TimeSpan max)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        var timer = clock.WaitForTimerAsync(e => e.Action is "create" or "change"
            && e.DueTime > TimeSpan.Zero && e.DueTime <= max, after, wait.Token);
        try
        {
            await Task.WhenAny(timer, work);
            return timer.IsCompleted || !work.IsCompleted ? await timer : null;
        }
        finally { await wait.CancelAsync(); }
    }

    public static void CheckRetry(IEnumerable<ResilienceLogLine> logs, string operation, string dependency)
    {
        var warnings = logs.Where(l => l.Level == LogLevel.Warning &&
            l.Category == typeof(ResiliencePipelineCache).FullName).ToArray();
        warnings.Length.ShouldBe(1);
        var fields = warnings[0].Properties;
        fields["Operation"].ShouldBe(operation);
        fields["Dependency"].ShouldBe(dependency);
        fields["RetryNumber"].ShouldBe("1");
        if (dependency == "linear")
        {
            fields["Reason"].ShouldBe("http:503");
            fields["DelayMs"].ShouldBe("1000");
        }
    }
}

// Observe the logical request above Polly and the physical requests at the transport.
internal sealed class ReadHttpHost : IDisposable
{
    public const string LinearName = "Resilience.LinearRead";
    public const string RunnerName = "Resilience.RunnerRead";
    public const string RunnerUrl = "https://runner-marker.test";
    public readonly ControlledTimeProvider Clock = new();
    public readonly List<ResilienceLogLine> Logs = [];
    public readonly List<(string? Operation, ResilienceBudget? Budget)> Logical = [];
    public readonly List<HttpRequestMessage> Wire = [];
    public readonly List<Reply> Replies = [];
    public readonly ScriptHandler Primary;
    public readonly ScriptHandler Named;
    public readonly ServiceProvider Services;
    public Func<int, Reply> Respond = _ => throw new InvalidOperationException("Unexpected send");
    public LinearTracker Linear => Services.GetRequiredService<LinearTracker>();
    public SessionRunnerHttpClient Runner { get; }
    public int Sends => Wire.Count;

    public ReadHttpHost(string name, int primarySeconds = 100, int runnerSeconds = 100,
        Action<ResilienceSettings>? configure = null, bool finiteFactory = false)
    {
        using var setup = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare");
        Primary = new(Send) { Clock = Clock.GetUtcNow };
        Named = new(Send) { Clock = Clock.GetUtcNow };
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IResilienceJitter>(new FixedResilienceJitter(1));
        services.AddLogging(builder => builder.AddFilter((category, _) =>
            category?.StartsWith("Antiphon.Resilience.", StringComparison.Ordinal) == true)
            .AddProvider(new CollectingLoggerProvider(Logs.Add)));
        services.AddHttpClient(name).AddHttpMessageHandler(() => new Observe(this))
            .ConfigurePrimaryHttpMessageHandler(() => Named);
        if (!finiteFactory)
            services.AddAntiphonResilience(new ConfigurationBuilder().Build());
        services.Configure<ResilienceSettings>(s =>
        {
            s.MaxRetryAttempts = 1;
            s.CircuitBreaker.MinimumThroughput = 100;
            configure?.Invoke(s);
        });
        services.Configure<SessionRunnerSettings>(s =>
        {
            s.BaseUrl = RunnerUrl;
            s.RequestTimeoutSeconds = runnerSeconds;
        });
        void Configure(HttpClient client)
        {
            client.Timeout = TimeSpan.FromSeconds(primarySeconds);
            client.DefaultRequestHeaders.Add("X-Read-Test", "primary-marker");
        }
        services.AddHttpClient<LinearTracker>(Configure).ConfigurePrimaryHttpMessageHandler(() => Primary);
        services.AddHttpClient<SessionRunnerHttpClient>(Configure).ConfigurePrimaryHttpMessageHandler(() => Primary);
        Services = services.BuildServiceProvider();
        Runner = Services.GetRequiredService<SessionRunnerHttpClient>();
    }

    private sealed class Observe(ReadHttpHost host) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Options.TryGetValue(ResilienceRequest.Operation, out var operation);
            request.Options.TryGetValue(ResilienceRequest.Budget, out var budget);
            host.Logical.Add((operation, budget));
            return base.SendAsync(request, ct);
        }
    }

    private Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct)
    {
        using var transport = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "run");
        Wire.Add(request);
        var reply = Respond(Sends);
        Replies.Add(reply);
        return Task.FromResult<HttpResponseMessage>(reply);
    }

    public sealed class Reply : HttpResponseMessage
    {
        public bool Disposed { get; private set; }
        public Reply(int status, string body = "{", int retryAfter = 1) : base((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (status != 200)
                Headers.RetryAfter = new(TimeSpan.FromSeconds(retryAfter));
        }
        protected override void Dispose(bool disposing)
        {
            Disposed |= disposing;
            base.Dispose(disposing);
        }
    }

    public async Task<Exception?> RunAsync(Func<CancellationToken, Task> invoke,
        bool cancelInDelay = false, int delays = 1, int seconds = 1, Action? pending = null)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ReadTestSupport.TestToken);
        int after = Clock.Events.Count;
        var work = invoke(caller.Token);
        try
        {
            for (int i = 0; i < delays; i++)
            {
                var delay = await ReadTestSupport.DelayAsync(Clock, after, work, TimeSpan.FromSeconds(seconds));
                if (delay is null) break;
                var count = Sends;
                Replies.Last().Disposed.ShouldBeTrue("disposed-before-wait");
                pending?.Invoke();
                if (cancelInDelay) await caller.CancelAsync();
                Clock.AdvanceTo(delay.Deadline.AddMilliseconds(-1));
                Sends.ShouldBe(count);
                after = Clock.Events.Count;
                Clock.AdvanceTo(delay.Deadline);
            }
            return await ReadTestSupport.ErrorAsync(work).WaitAsync(TimeSpan.FromSeconds(5), ReadTestSupport.TestToken);
        }
        finally
        {
            await caller.CancelAsync();
            await ReadTestSupport.ErrorAsync(work);
        }
    }

    public void CheckReplay(string operation, string url)
    {
        Logical.Count.ShouldBe(1);
        Logical[0].Operation.ShouldBe(operation);
        Logical[0].Budget.ShouldNotBeNull().Elapsed.ShouldBe(TimeSpan.FromSeconds(1));
        Primary.Sends.ShouldBe(0);
        Named.Sends.ShouldBe(2);
        ReferenceEquals(Wire[0], Wire[1]).ShouldBeFalse();
        Named.ObservedAt[0].ShouldBe(Clock.GetUtcNow().AddSeconds(-1));
        Named.ObservedAt[1].ShouldBe(Clock.GetUtcNow());
        Named.Bodies[0].SequenceEqual(Named.Bodies[1]).ShouldBeTrue("same-bytes");
        foreach (var request in Wire)
        {
            request.Method.ShouldBe(HttpMethod.Post);
            (request.RequestUri == new Uri(url)).ShouldBeTrue();
            request.Headers.GetValues("X-Read-Test").Single().ShouldBe("primary-marker");
            request.Content!.Headers.ContentType!.MediaType.ShouldBe("application/json");
            request.Content.Headers.ContentType.CharSet.ShouldBe("utf-8");
        }
        Replies.All(r => r.Disposed).ShouldBeTrue("terminal-disposal");
    }

    public void CheckPrimary()
    {
        Named.Sends.ShouldBe(0);
        Primary.Sends.ShouldBe(1);
        Logical.ShouldBeEmpty();
        Wire.Single().Options.TryGetValue(ResilienceRequest.Operation, out _).ShouldBeFalse();
        Wire.Single().Options.TryGetValue(ResilienceRequest.Budget, out _).ShouldBeFalse();
    }

    public void Dispose()
    {
        using var teardown = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "cleanup");
        Services.Dispose();
        Primary.Dispose();
        Named.Dispose();
    }
}

// Run the fault after the headers have arrived, on the actual body-copy token.
internal sealed class ScriptedBody(Action<CancellationToken> onCopy, string body = "") : HttpContent
{
    public ScriptedBody(Action onCopy, string body = "") : this(_ => onCopy(), body) { }

    public bool Started { get; private set; }

    public static ScriptedBody Reset() => new(() =>
        throw new IOException("body reset", new SocketException((int)SocketError.ConnectionReset)));

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        Started = true;
        onCopy(ct);
        ct.ThrowIfCancellationRequested();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(body), ct);
    }

    protected override bool TryComputeLength(out long length) { length = 0; return false; }
}

// Hold either the buffer copy or the first read of the independently opened decode stream.
internal sealed class ReadDeadline : HttpContent
{
    private readonly TaskCompletionSource<CancellationToken> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RetainedCancellationRegistration _registration = new();
    private bool _decode;
    private bool _buffered;
    private bool _canceled;

    private Task HoldAsync(CancellationToken token)
    {
        _registration.Register(token, () => _canceled = true);
        _entered.TrySetResult(token);
        return _release.Task.WaitAsync(token);
    }

    private sealed class DecodeStream(ReadDeadline owner) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> memory, CancellationToken cancellationToken = default)
        {
            await owner.HoldAsync(cancellationToken);
            return 0;
        }
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new DecodeStream(this));
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        if (!_decode) await HoldAsync(ct);
        await stream.WriteAsync("""{"data":{"issues":{"nodes":[]}}}"""u8.ToArray(), ct);
        _buffered = true;
    }

    protected override bool TryComputeLength(out long length) { length = 0; return false; }

    public static async Task VerifyAsync(ReadHttpHost host, Func<CancellationToken, Task> invoke,
        int seconds, string label, bool problem = false, bool decode = false)
    {
        using var gate = new ReadDeadline { _decode = decode };
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ReadTestSupport.TestToken);
        using var registration = gate._registration;
        if (decode) _ = await gate.ReadAsStreamAsync();
        var longRun = seconds == 120;
        int expected = longRun ? 24 : 2;
        int delaySeconds = longRun ? 5 : 1;
        host.Respond = n => n < expected ? new(503, retryAfter: delaySeconds)
            : new ReadHttpHost.Reply(problem ? 503 : 200) { Content = gate };
        var start = host.Clock.GetUtcNow();
        int after = host.Clock.Events.Count;
        var work = invoke(caller.Token);
        try
        {
            for (var i = 1; i < expected; i++)
            {
                var delay = await ReadTestSupport.DelayAsync(host.Clock, after, work, TimeSpan.FromSeconds(delaySeconds));
                if (delay is null) break;
                delay.DueTime.ShouldBe(TimeSpan.FromSeconds(delaySeconds));
                host.Replies.Last().Disposed.ShouldBeTrue();
                host.Clock.AdvanceTo(delay.Deadline.AddMilliseconds(-1));
                host.Sends.ShouldBe(i);
                after = host.Clock.Events.Count;
                host.Clock.AdvanceTo(delay.Deadline);
            }

            await Task.WhenAny(work, gate._entered.Task).WaitAsync(TimeSpan.FromSeconds(5), ReadTestSupport.TestToken);
            host.Sends.ShouldBe(expected, "deadline-sends");
            gate._entered.Task.IsCompletedSuccessfully.ShouldBeTrue("body-entered");
            gate._buffered.ShouldBe(decode);
            var token = await gate._entered.Task;
            var budget = host.Logical.Single().Budget!;
            var duration = TimeSpan.FromSeconds(seconds);
            host.Clock.AdvanceTo(start + duration - TimeSpan.FromMilliseconds(1));
            token.IsCancellationRequested.ShouldBeFalse();
            work.IsCompleted.ShouldBeFalse();
            var before = (budget.Elapsed, budget.Remaining);
            host.Clock.AdvanceTo(start + duration);
            token.IsCancellationRequested.ShouldBeTrue(label);
            gate._canceled.ShouldBeTrue();
            before.ShouldBe((duration - TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)));
            (budget.Duration, budget.Elapsed, budget.Remaining).ShouldBe((duration, duration, TimeSpan.Zero));
            var error = await ReadTestSupport.ErrorAsync(work).WaitAsync(TimeSpan.FromSeconds(5), ReadTestSupport.TestToken);
            (error is OperationCanceledException).ShouldBeTrue(label);
            host.Clock.Advance(TimeSpan.FromSeconds(5));
            host.Sends.ShouldBe(expected);
            host.Replies.Last().Disposed.ShouldBeTrue();
        }
        finally
        {
            await caller.CancelAsync();
            gate._release.TrySetResult();
            await ReadTestSupport.ErrorAsync(work);
        }
    }
}
