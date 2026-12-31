using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using System.Reflection;

namespace Antiphon.Observability;

public enum StartupOperation { ConfigLoad, DatabaseConnect, DatabaseCreate, Migrate, Seed, Setup, HostBuild, HostStart, ListenersReady, RunnerRegistration, Adoption }
public enum ExternalOperation { Database, Git, Http, Filesystem }
public sealed record StartupMeasurement(string Phase, string Operation, double ElapsedMs, string Outcome);
public sealed record StartupSnapshot(string RunId, IReadOnlyList<StartupMeasurement> Phases, string SourceSha = "unknown");

/// <summary>Instance-owned timing. Labels are closed enums; payloads cannot enter telemetry.</summary>
public sealed class LiveTiming(ILogger<LiveTiming> logger) : IDisposable
{
    public const string SourceName = "Antiphon.Live";
    private static readonly Regex SubjectToken = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly ActivitySource _source = new(SourceName);
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private readonly string _sourceSha = BuildSha();
    private readonly object _gate = new();
    private readonly Queue<StartupMeasurement> _startup = new();
    private ILogger<LiveTiming> _logger = logger;

    // The bootstrap sink is replaced after the host builds; no process-global logger is owned here.
    public void AttachLogger(ILogger<LiveTiming> logger) => Volatile.Write(ref _logger, logger);

    public Phase BeginStartup(StartupOperation operation)
    {
        var (phase, name) = operation switch
        {
            StartupOperation.ConfigLoad => ("fixture-setup", "config-load"),
            StartupOperation.DatabaseConnect => ("fixture-setup", "database-connect"),
            StartupOperation.DatabaseCreate => ("db-create", "create"),
            StartupOperation.Migrate => ("db-migrate", "migrate"),
            StartupOperation.Seed => ("fixture-setup", "seed"),
            StartupOperation.HostBuild => ("host-startup", "host-build"),
            StartupOperation.HostStart => ("host-startup", "host-start"),
            StartupOperation.ListenersReady => ("host-startup", "listeners-ready"),
            StartupOperation.RunnerRegistration => ("network", "runner-registration"),
            StartupOperation.Adoption => ("fixture-setup", "adoption"),
            _ => ("fixture-setup", "setup")
        };
        return new Phase(this, phase, name, true);
    }

    /// <summary>
    /// One hosted service's <c>StartAsync</c>. The subject is a type token. Anything else is not recorded.
    /// These rows stay out of the startup snapshot, which is capped at 64.
    /// </summary>
    public Phase BeginHostedService(string? subject)
    {
        var accepted = subject != null && SubjectToken.IsMatch(subject);
        return new Phase(this, "host-startup", "hosted-service", startup: false, subject: accepted ? subject : null, emit: accepted);
    }

    /// <summary>The host's private service list could not be armed. One fixed line, no snapshot row.</summary>
    public void NoteHostedServiceSplitSkipped()
    {
        try
        {
            Volatile.Read(ref _logger).LogInformation(
                "LIVE_TIMING phase={Phase} operation={Operation} outcome={Outcome}",
                "host-startup", "hosted-service", "skipped");
        }
        catch { /* Telemetry must not change startup. */ }
    }

    public Phase BeginExternal(ExternalOperation operation)
    {
        var (phase, name) = ExternalLabels(operation);
        return new Phase(this, phase, name, false);
    }

    public void RecordExternal(ExternalOperation operation, TimeSpan duration, bool succeeded)
    {
        var (phase, name) = ExternalLabels(operation);
        var activity = Start(phase, name, duration);
        Finish(phase, name, duration.TotalMilliseconds, succeeded, false, activity, subject: null, emit: true);
    }

    private static (string Phase, string Name) ExternalLabels(ExternalOperation operation) => operation switch
    {
        ExternalOperation.Database => ("db-query", "database"),
        ExternalOperation.Git => ("process-wait", "git"),
        ExternalOperation.Http => ("network", "http"),
        _ => ("filesystem", "filesystem")
    };

    public StartupSnapshot ReadStartup()
    {
        lock (_gate) return new(_runId, Array.AsReadOnly(_startup.ToArray()), _sourceSha);
    }

    private Activity? Start(string phase, string operation, TimeSpan? observedDuration = null)
    {
        try
        {
            if (!_source.HasListeners()) return null;
            return _source.StartActivity(operation, ActivityKind.Internal, Activity.Current?.Context ?? default,
                tags: new ActivityTagsCollection { ["phase"] = phase, ["operation"] = operation, ["run.id"] = _runId, ["source.sha"] = _sourceSha },
                startTime: DateTimeOffset.UtcNow - (observedDuration ?? TimeSpan.Zero));
        }
        catch { return null; } // A listener cannot replace the application result.
    }

    private void Finish(string phase, string operation, double elapsedMs, bool succeeded, bool startup, Activity? activity, string? subject, bool emit)
    {
        if (!emit)
        {
            try { activity?.Dispose(); } catch { /* Best effort. */ }
            return;
        }
        var outcome = succeeded ? "completed" : "failed-or-canceled";
        if (startup && subject == null)
            lock (_gate)
            {
                if (_startup.Count == 64) _startup.Dequeue();
                _startup.Enqueue(new(phase, operation, elapsedMs, outcome));
            }
        try
        {
            if (subject != null) activity?.SetTag("subject", subject);
            activity?.SetTag("outcome", outcome);
            activity?.SetTag("elapsed.ms", elapsedMs);
            activity?.SetStatus(succeeded ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            activity?.Dispose();
        }
        catch { /* Best effort, including user-supplied Activity listeners. */ }
        try
        {
            var sink = Volatile.Read(ref _logger);
            if (subject != null)
                sink.LogInformation("LIVE_TIMING run={RunId} phase={Phase} operation={Operation} subject={Subject} elapsedMs={ElapsedMs} outcome={Outcome}",
                    _runId, phase, operation, subject, elapsedMs, outcome);
            else if (startup)
                sink.LogInformation("LIVE_TIMING run={RunId} phase={Phase} operation={Operation} elapsedMs={ElapsedMs} outcome={Outcome}",
                    _runId, phase, operation, elapsedMs, outcome);
            else if (elapsedMs > 1000)
                sink.LogWarning("LIVE_SLOW_CALL run={RunId} phase={Phase} operation={Operation} elapsedMs={ElapsedMs} outcome={Outcome}",
                    _runId, phase, operation, elapsedMs, outcome);
        }
        catch { /* Telemetry must not change the measured operation's outcome. */ }
    }

    private static string BuildSha()
    {
        var version = typeof(LiveTiming).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var sha = version?.Split('+').LastOrDefault();
        return sha is { Length: 40 or 64 } && sha.All(Uri.IsHexDigit) ? sha.ToLowerInvariant() : "unknown";
    }

    /// <summary>Ends the startup envelope at ApplicationStarted, including hosted-service startup.</summary>
    public Phase ObserveHostStartup(IHostApplicationLifetime lifetime)
    {
        // Completion runs in the host's callback context, so this envelope must not
        // remain the ambient parent of the application's later work.
        var parent = Activity.Current;
        var phase = BeginStartup(StartupOperation.HostStart);
        Activity.Current = parent;
        lifetime.ApplicationStarted.Register(() =>
        {
            var callbackParent = Activity.Current;
            try
            {
                phase.Complete();
                phase.Dispose();
                using var ready = BeginStartup(StartupOperation.ListenersReady);
                ready.Complete();
            }
            finally { Activity.Current = callbackParent; }
        });
        return phase;
    }

    public void Dispose() => _source.Dispose();

    public sealed class Phase : IDisposable
    {
        private readonly LiveTiming _owner;
        private readonly string _phase;
        private readonly string _operation;
        private readonly bool _startup;
        private readonly string? _subject;
        private readonly bool _emit;
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly Activity? _activity;
        private int _state; // 0 incomplete, 1 complete, 2 disposed incomplete, 3 disposed complete
        internal Phase(LiveTiming owner, string phase, string operation, bool startup, string? subject = null, bool emit = true)
        {
            _owner = owner; _phase = phase; _operation = operation; _startup = startup; _subject = subject; _emit = emit;
            _activity = emit ? owner.Start(phase, operation) : null;
        }
        public void Complete() => Interlocked.CompareExchange(ref _state, 1, 0);
        public void Dispose()
        {
            var state = Volatile.Read(ref _state);
            while (state < 2)
            {
                var previous = Interlocked.CompareExchange(ref _state, state + 2, state);
                if (previous == state)
                {
                    _owner.Finish(_phase, _operation, Stopwatch.GetElapsedTime(_start).TotalMilliseconds, state == 1, _startup, _activity, _subject, _emit);
                    return;
                }
                state = previous;
            }
        }
    }
}
