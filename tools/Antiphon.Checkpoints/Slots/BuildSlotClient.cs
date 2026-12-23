using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Antiphon.Checkpoints;

public interface IBuildSlotClient
{
    Task<SlotSession> ProbeAsync(CancellationToken cancellationToken);
    Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken);
}

public sealed record SlotSession(string Mode, int MaxCpuCount, int ExitCode = 0,
    string? SlotReason = null, SlotDiagnostic? Diagnostic = null);

public sealed class SlotLease : IAsyncDisposable
{
    public string State { get; init; } = "unavailable";
    public int WaitedSeconds { get; init; }
    public int MaxCpuCount { get; init; } = 4;
    public int ExitCode { get; init; }
    public string? SlotReason { get; init; }
    public SlotDiagnostic? Diagnostic { get; init; }
    public string? LeaseId { get; init; }
    internal string? BrokerEndpoint { get; init; }
    public Func<CancellationToken, Task>? ReleaseAsync { get; init; }

    /// <summary>
    /// Hands this lease to the driver named by the label: the same broker lease as a grant of its own that waited 0 s, or
    /// null when the broker no longer confirms the lease. The caller disposes the returned lease, or this one on null.
    /// </summary>
    internal Func<string, CancellationToken, Task<SlotLease?>>? CarryAsync { get; init; }

    public ValueTask DisposeAsync() =>
        ReleaseAsync is null ? ValueTask.CompletedTask : new ValueTask(ReleaseAsync(CancellationToken.None));
}

public sealed class BuildSlotClient : IBuildSlotClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly HttpClient _http;
    private readonly string _endpoint;
    private readonly TimeSpan _grace;
    private readonly TimeSpan _wait;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<TimeSpan, CancellationToken, Task> _renewalDelay;
    private readonly Action<string>? _log;
    private readonly int _pid;
    private readonly string? _processStartUtc;
    private readonly ILeaseHolderSource? _holders;
    private readonly string? _sensitiveToken;
    private readonly TimeProvider _timeProvider;
    private readonly (string? TaskId, string? SessionId)? _owner;
    private readonly bool _guessedAddress;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _held = new(StringComparer.Ordinal);

    public BuildSlotClient(HttpMessageHandler handler, string endpoint, TimeSpan? grace = null,
        TimeSpan? wait = null, Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null,
        int? pid = null, string? processStartUtc = null, ILeaseHolderSource? holders = null,
        string? sensitiveToken = null, Func<TimeSpan, CancellationToken, Task>? renewalDelay = null,
        TimeProvider? timeProvider = null, (string? TaskId, string? SessionId)? owner = null, bool guessedAddress = false)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        _endpoint = endpoint.TrimEnd('/');
        _grace = grace ?? TimeSpan.FromSeconds(60);
        _wait = wait ?? TimeSpan.FromMinutes(45);
        RunBudgetClock.Validate(_wait, "slotWaitMinutes");
        _timeProvider = timeProvider ?? TimeProvider.System;
        _clock = clock ?? _timeProvider.GetUtcNow;
        _delay = delay ?? ((span, token) => Task.Delay(span, _timeProvider, token));
        _renewalDelay = renewalDelay ?? ((span, token) => Task.Delay(span, token));
        _log = log;
        _pid = pid ?? Environment.ProcessId;
        _processStartUtc = processStartUtc;
        _holders = holders;
        _sensitiveToken = sensitiveToken;
        _owner = owner;
        _guessedAddress = guessedAddress;
    }

    public static string DefaultEndpoint(bool isWindows)
    {
        var fromEnv = Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOTS_URL");
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return fromEnv.Trim().TrimEnd('/');
        return isWindows ? "http://localhost:17204/build-slots" : "http://127.0.0.1:8080/build-slots";
    }

    /// <summary>
    /// The endpoint is only <see cref="DefaultEndpoint"/>'s guess on a host with no session runner of its own: nothing
    /// configured an address and the host is not Windows (whose default is the desktop's runner).
    /// </summary>
    public static bool IsGuessedAddress(bool isWindows) => IsGuessedAddress(isWindows, Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOTS_URL"));
    internal static bool IsGuessedAddress(bool isWindows, string? configured) => !isWindows && string.IsNullOrWhiteSpace(configured);

    // Only the operating system's own "nothing listens there" answer; a timeout, a name failure and a 5xx are not it.
    private static bool IsRefused(Exception failure) =>
        failure is HttpRequestException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } };

    public async Task<SlotSession> ProbeAsync(CancellationToken cancellationToken)
    {
        var started = _clock();
        // The grace is for a broker that is restarting. A guessed address that refuses twice in a row has none.
        var refusals = 0;
        SlotDiagnostic? answered = null;
        SlotDiagnostic? last = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await _http.GetAsync(_endpoint, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var elapsed = Seconds(started);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    var notFound = SlotDiagnostic.Answer("probe", 404, "broker_not_found", body, elapsed, _sensitiveToken);
                    Note(notFound);
                    return new SlotSession("unavailable", 4, SlotReason: notFound.Reason, Diagnostic: notFound);
                }
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    if (!TryListing(body, out var enabled, out var cpu))
                        return RefusedSession(Observe("probe", 200, "invalid_listing", body, elapsed));
                    var mode = enabled ? "enabled" : "unlimited";
                    _log?.Invoke($"BUILD SLOT operation=probe status=200 reason={mode} maxcpucount={cpu} elapsed={elapsed}s");
                    return new SlotSession(mode, cpu);
                }
                var reason = SlotDiagnostic.ReasonOf(body, "http_" + (int)response.StatusCode);
                last = Observe("probe", (int)response.StatusCode, reason, body, elapsed);
                if ((int)response.StatusCode < 500)
                    return RefusedSession(last);
                answered = last;
                refusals = -1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                last = SlotDiagnostic.Failure("probe", "runner_unreachable", ex, Seconds(started), _sensitiveToken);
                Note(last);
                // Any other failure puts the probe back on the full grace for good.
                refusals = _guessedAddress && refusals >= 0 && IsRefused(ex) ? refusals + 1 : -1;
            }
            if (refusals == 2 || SecondsSince(started) >= _grace)
                break;
            if (refusals == 1)
                await _delay(TimeSpan.FromSeconds(Math.Min(1, _grace.TotalSeconds)), cancellationToken).ConfigureAwait(false);
            else
                await DelayGrace(started, cancellationToken).ConfigureAwait(false);
        }
        if (answered is not null)
            return RefusedSession(answered with { ElapsedSeconds = Seconds(started) });
        var fallback = last ?? new SlotDiagnostic("probe", null, "runner_unreachable", null, null, Seconds(started));
        _log?.Invoke(fallback.Line() + " fallback=unleased");
        return new SlotSession("unleased", 4, SlotReason: "runner_unreachable", Diagnostic: fallback);
    }

    public async Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
    {
        var started = _clock();
        SlotDiagnostic? last = null;
        using var deadline = new CancellationTokenSource(_wait, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var lease = await AcquireCoreAsync(session, label, value => last = value, linked.Token).ConfigureAwait(false);
            if (linked.IsCancellationRequested)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
            }
            return lease;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"BUILD SLOT timeout label={SlotDiagnostic.Excerpt(label, _sensitiveToken)} after {Seconds(started)}s reason=slot-admission-deadline-exceeded");
            return new SlotLease { State = "timeout", ExitCode = ExitCodes.SlotTimeout, WaitedSeconds = Seconds(started),
                SlotReason = last?.Reason ?? "slot-admission-deadline-exceeded", Diagnostic = last };
        }
    }

    private async Task<SlotLease> AcquireCoreAsync(SlotSession session, string label,
        Action<SlotDiagnostic> observed, CancellationToken cancellationToken)
    {
        if (session.ExitCode != 0 || session.Mode == "refused")
            return RefusedLease(session.Diagnostic ?? new SlotDiagnostic("probe", null,
                session.SlotReason ?? "probe_refused", null, null, 0), session.Diagnostic?.ElapsedSeconds ?? 0, label);
        if (session.Mode is "unavailable" or "unleased" or "unlimited" or "off")
            return new SlotLease
            {
                State = session.Mode == "off" ? "skipped" : session.Mode,
                MaxCpuCount = session.MaxCpuCount,
                SlotReason = session.SlotReason,
                Diagnostic = session.Diagnostic,
            };
        if (session.Mode != "enabled")
            return RefusedLease(new SlotDiagnostic("probe", null, "invalid_session", null, null, 0), 0, label);

        var started = _clock();
        var lastPrinted = started - TimeSpan.FromMinutes(2);
        SlotDiagnostic? answered = null;
        SlotDiagnostic? last = null;
        DateTimeOffset? unansweredStarted = null;
        ILeaseHolder? holder = null;
        try
        {
            try
            {
                holder = _holders?.Open();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return RefusedLease(SlotDiagnostic.Failure("acquire", "holder_identity_unavailable", ex, Seconds(started), _sensitiveToken), Seconds(started), label);
            }
            var pid = holder?.Pid ?? _pid;
            var processStart = holder?.ProcessStartUtc ?? _processStartUtc;
            if (pid <= 0 || string.IsNullOrWhiteSpace(processStart))
                return RefusedLease(new SlotDiagnostic("acquire", null, "holder_identity_unavailable", null, null, Seconds(started)), Seconds(started), label);
            var replacements = 0;
            var (taskId, sessionId) = _owner ?? (Environment.GetEnvironmentVariable("ANTIPHON_TASK_ID"),
                Environment.GetEnvironmentVariable("ANTIPHON_SESSION_ID"));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var content = new StringContent(JsonSerializer.Serialize(new
                    {
                        pid,
                        processStartUtc = processStart,
                        label,
                        sessionId,
                        taskId,
                    }, Json), Encoding.UTF8, "application/json");
                    using var response = await _http.PostAsync(_endpoint, content, cancellationToken).ConfigureAwait(false);
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var elapsed = Seconds(started);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        if (!TryGrant(body, out var leaseId, out var cpu, out var renewEvery, out var unlimited))
                        {
                            // A syntactically identifiable grant may need cleanup even if another field is invalid.
                            var orphanId = ReadString(body, "leaseId");
                            if (!string.IsNullOrWhiteSpace(orphanId) && !_held.ContainsKey(orphanId))
                                await ReleaseAsync(orphanId, label, CancellationToken.None).ConfigureAwait(false);
                            return RefusedLease(Observe("acquire", 200, "invalid_grant", body, elapsed, label), elapsed, label);
                        }
                        if (unlimited)
                        {
                            _log?.Invoke($"BUILD SLOT label={SlotDiagnostic.Excerpt(label, _sensitiveToken)} operation=acquire status=200 reason=unlimited maxcpucount={cpu} elapsed={elapsed}s");
                            return new SlotLease { State = "unlimited", MaxCpuCount = cpu, WaitedSeconds = elapsed };
                        }
                        if (!_held.TryAdd(leaseId!, 0))
                        {
                            if (_holders is null || holder is null || replacements >= 3)
                                return RefusedLease(Observe("acquire", 200, "shared_lease", body, elapsed, label), elapsed, label);
                            await holder.DisposeAsync().ConfigureAwait(false);
                            holder = null;
                            try { holder = _holders.Open(); }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                return RefusedLease(SlotDiagnostic.Failure("acquire", "holder_identity_unavailable", ex, Seconds(started), _sensitiveToken), Seconds(started), label);
                            }
                            pid = holder.Pid;
                            processStart = holder.ProcessStartUtc;
                            if (pid <= 0 || string.IsNullOrWhiteSpace(processStart))
                                return RefusedLease(new SlotDiagnostic("acquire", null, "holder_identity_unavailable", null, null, Seconds(started)), Seconds(started), label);
                            replacements++;
                            continue;
                        }
                        try
                        {
                            _log?.Invoke($"BUILD SLOT granted lease={leaseId} label={SlotDiagnostic.Excerpt(label, _sensitiveToken)} waited={elapsed}s maxcpucount={cpu}");
                        }
                        catch
                        {
                            _held.TryRemove(leaseId!, out _);
                            await ReleaseAsync(leaseId!, label, CancellationToken.None).ConfigureAwait(false);
                            throw;
                        }
                        var owned = holder;
                        holder = null;
                        // The label of the driver that holds the lease now: a carried lease's later lines name the row.
                        var current = label;
                        var renewalStop = renewEvery > 0 ? new CancellationTokenSource() : null;
                        var renewal = renewalStop is null ? Task.CompletedTask
                            : RenewUntilReleasedAsync(leaseId!, () => current, renewEvery, renewalStop.Token);
                        var endpoint = response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } broker
                            ? broker.AbsoluteUri : _endpoint;
                        async Task Release(CancellationToken token)
                        {
                            try
                            {
                                if (renewalStop is not null)
                                {
                                    renewalStop.Cancel();
                                    await renewal.ConfigureAwait(false);
                                }
                                await ReleaseAsync(leaseId!, current, token).ConfigureAwait(false);
                            }
                            finally
                            {
                                renewalStop?.Dispose();
                                _held.TryRemove(leaseId!, out _);
                                if (owned is not null)
                                    await owned.DisposeAsync().ConfigureAwait(false);
                            }
                        }
                        async Task<SlotLease?> Carry(string next, CancellationToken token)
                        {
                            if (!await ConfirmAsync(leaseId!, next, token).ConfigureAwait(false))
                                return null;
                            _log?.Invoke($"BUILD SLOT carried lease={leaseId} label={SlotDiagnostic.Excerpt(next, _sensitiveToken)} from={SlotDiagnostic.Excerpt(current, _sensitiveToken)} waited=0s maxcpucount={cpu}");
                            current = next;
                            return new SlotLease
                            {
                                State = "granted", LeaseId = leaseId, MaxCpuCount = cpu, BrokerEndpoint = endpoint, ReleaseAsync = Release,
                            };
                        }
                        return new SlotLease
                        {
                            State = "granted", LeaseId = leaseId, MaxCpuCount = cpu, BrokerEndpoint = endpoint,
                            WaitedSeconds = elapsed, ReleaseAsync = Release, CarryAsync = Carry,
                        };
                    }
                    var reason = SlotDiagnostic.ReasonOf(body, "http_" + (int)response.StatusCode);
                    var queued = response.StatusCode == HttpStatusCode.Conflict && reason is ("build_slot_busy" or "build_slot_memory_floor");
                    // A queued waiter logs its refusal when the reason changes and once a minute, however often it asks.
                    last = queued && last?.Reason == reason && _clock() - lastPrinted < TimeSpan.FromMinutes(1)
                        ? SlotDiagnostic.Answer("acquire", (int)response.StatusCode, reason, body, elapsed, _sensitiveToken)
                        : Observe("acquire", (int)response.StatusCode, reason, body, elapsed, label);
                    observed(last);
                    if (queued)
                    {
                        // A busy reply is a live broker answer. Transport grace starts afresh
                        // only if a later request stops receiving an answer.
                        unansweredStarted = null;
                        answered = null;
                        if (SecondsSince(started) >= _wait)
                        {
                            _log?.Invoke($"BUILD SLOT timeout label={SlotDiagnostic.Excerpt(label, _sensitiveToken)} after {(int)_wait.TotalSeconds}s reason={reason}");
                            return new SlotLease { State = "timeout", ExitCode = ExitCodes.SlotTimeout,
                                WaitedSeconds = elapsed, MaxCpuCount = 0, SlotReason = reason, Diagnostic = last };
                        }
                        if (_clock() - lastPrinted >= TimeSpan.FromMinutes(1))
                        {
                            _log?.Invoke($"BUILD SLOT waiting label={SlotDiagnostic.Excerpt(label, _sensitiveToken)} reason={reason} elapsed={(int)(_clock() - started).TotalMinutes}m");
                            lastPrinted = _clock();
                        }
                        var delay = QueuedDelay(reason, ReadInt(body, "queuePosition", 0), ReadInt(body, "retryAfterMs", 5000));
                        var remaining = _wait - SecondsSince(started);
                        await _delay(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    if ((int)response.StatusCode < 500)
                        return RefusedLease(last, elapsed, label);
                    answered = last;
                    unansweredStarted ??= _clock();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    last = SlotDiagnostic.Failure("acquire", "runner_unreachable", ex, Seconds(started), _sensitiveToken);
                    observed(last);
                    Note(last, label);
                    unansweredStarted ??= _clock();
                }
                if (_clock() - unansweredStarted.Value >= _grace)
                    break;
                await DelayGrace(unansweredStarted.Value, cancellationToken).ConfigureAwait(false);
            }
            if (answered is not null)
                return RefusedLease(answered, Seconds(started), label);
            var fallback = last ?? new SlotDiagnostic("acquire", null, "runner_unreachable", null, null, Seconds(started));
            _log?.Invoke(fallback.Line(label, _sensitiveToken) + " fallback=unleased");
            return new SlotLease { State = "unleased", MaxCpuCount = 4,
                WaitedSeconds = Seconds(started), SlotReason = "runner_unreachable", Diagnostic = fallback };
        }
        finally
        {
            if (holder is not null)
                await holder.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The broker grants in queue order and never calls back, so a freed slot stays idle until the waiter at the head asks
    // again. A waiter asks after one second per place in the queue, never later than the broker's own interval. Asking
    // sooner cannot overtake anyone. Memory frees on its own schedule, so that refusal keeps the broker's interval.
    internal static TimeSpan QueuedDelay(string reason, int queuePosition, int retryAfterMs)
    {
        var broker = TimeSpan.FromMilliseconds(Math.Clamp(retryAfterMs, 1, 60_000));
        if (reason != "build_slot_busy" || queuePosition < 1)
            return broker;
        var place = TimeSpan.FromSeconds(Math.Min(queuePosition, 60));
        return place < broker ? place : broker;
    }

    // Whether the broker still counts this lease. Its renew route answers 204 for a live lease in both liveness modes and
    // 404 for one it released or reaped; an older broker without the route is a no.
    private async Task<bool> ConfirmAsync(string leaseId, string label, CancellationToken ct)
    {
        try
        {
            using var response = await _http.PostAsync(_endpoint + "/" + leaseId + "/renew", null, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent)
                return true;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Observe("carry", (int)response.StatusCode, SlotDiagnostic.ReasonOf(body, "http_" + (int)response.StatusCode), body, 0, label);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            Note(SlotDiagnostic.Failure("carry", "runner_unreachable", ex, 0, _sensitiveToken), label);
        }
        return false;
    }

    private async Task RenewUntilReleasedAsync(string leaseId, Func<string> label, int everySeconds, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _renewalDelay(TimeSpan.FromSeconds(everySeconds), ct).ConfigureAwait(false);
                using var response = await _http.PostAsync(_endpoint + "/" + leaseId + "/renew", null, ct).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.NoContent)
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var diagnostic = Observe("renew", (int)response.StatusCode,
                        SlotDiagnostic.ReasonOf(body, "http_" + (int)response.StatusCode), body, 0, label());
                    if (response.StatusCode == HttpStatusCode.NotFound)
                        return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                Note(SlotDiagnostic.Failure("renew", "runner_unreachable", ex, 0, _sensitiveToken), label());
            }
        }
    }

    private async Task ReleaseAsync(string leaseId, string label, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.DeleteAsync(_endpoint + "/" + leaseId, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent)
                _log?.Invoke($"BUILD SLOT released lease={leaseId} label={SlotDiagnostic.Excerpt(label, _sensitiveToken)}");
            else
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                Observe("release", (int)response.StatusCode,
                    SlotDiagnostic.ReasonOf(body, "http_" + (int)response.StatusCode), body, 0, label);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            Note(SlotDiagnostic.Failure("release", "runner_unreachable", ex, 0, _sensitiveToken), label);
        }
    }

    private SlotSession RefusedSession(SlotDiagnostic diagnostic)
    {
        _log?.Invoke(diagnostic.Line() + " final=refused");
        return new SlotSession("refused", 0, ExitCodes.Invalid, diagnostic.Reason, diagnostic);
    }

    private SlotLease RefusedLease(SlotDiagnostic diagnostic, int waited, string label)
    {
        _log?.Invoke(diagnostic.Line(label, _sensitiveToken) + " final=refused");
        return new SlotLease { State = "refused", ExitCode = ExitCodes.Invalid,
            MaxCpuCount = 0, WaitedSeconds = waited, SlotReason = diagnostic.Reason, Diagnostic = diagnostic };
    }

    private SlotDiagnostic Observe(string operation, int status, string reason, string body, int elapsed, string? label = null)
    {
        var diagnostic = SlotDiagnostic.Answer(operation, status, reason, body, elapsed, _sensitiveToken);
        Note(diagnostic, label);
        return diagnostic;
    }

    private void Note(SlotDiagnostic diagnostic, string? label = null) => _log?.Invoke(diagnostic.Line(label, _sensitiveToken));
    private int Seconds(DateTimeOffset started) => Math.Max(0, (int)(_clock() - started).TotalSeconds);
    private TimeSpan SecondsSince(DateTimeOffset started) => _clock() - started;

    private async Task DelayGrace(DateTimeOffset started, CancellationToken cancellationToken)
    {
        var remaining = _grace - SecondsSince(started);
        if (remaining > TimeSpan.Zero)
            await _delay(remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
    }

    private static bool TryListing(string body, out bool enabled, out int cpu)
    {
        enabled = false;
        cpu = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("enabled", out var flag)
                || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("maxCpuCount", out var max)
                || max.ValueKind != JsonValueKind.Number || !max.TryGetInt32(out cpu) || cpu <= 0
                || !root.TryGetProperty("budget", out var budget)
                || budget.ValueKind != JsonValueKind.Number || !budget.TryGetInt32(out var n) || n <= 0)
                return false;
            enabled = flag.GetBoolean();
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryGrant(string body, out string? leaseId, out int cpu, out int renewEvery, out bool unlimited)
    {
        leaseId = null; cpu = 0; renewEvery = 0; unlimited = false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("maxCpuCount", out var max)
                || max.ValueKind != JsonValueKind.Number || !max.TryGetInt32(out cpu) || cpu <= 0)
                return false;
            if (root.TryGetProperty("unlimited", out var flag))
            {
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                unlimited = flag.GetBoolean();
            }
            if (unlimited) return true;
            if (!root.TryGetProperty("leaseId", out var id) || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(leaseId = id.GetString())) return false;
            if (root.TryGetProperty("renewEverySeconds", out var renew) && renew.ValueKind != JsonValueKind.Null)
            {
                if (renew.ValueKind != JsonValueKind.Number || !renew.TryGetInt32(out renewEvery) || renewEvery < 0)
                    return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static int ReadInt(string json, string name, int fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)) return n;
        }
        catch (JsonException) { }
        return fallback;
    }

    private static string? ReadString(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        catch (JsonException) { }
        return null;
    }
}
