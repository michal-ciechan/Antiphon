using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.GitInProcess;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

public sealed class CodexQuotaProbeSettings
{
    public bool Enabled { get; set; }
    public string QualifiedVersion { get; set; } = "";
    public string Executable { get; set; } = "";
    public string HomeRoot { get; set; } = "";
    public CodexQuotaProbeBinding[] Bindings { get; set; } = [];
}

public sealed record CodexQuotaProbeBinding
{
    public Guid BindingId { get; init; }
    public long Generation { get; init; }
    public string UserId { get; init; } = "";
    public string WorkspaceId { get; init; } = "";
}

/// <summary>Runs the qualified stdio protocol against a dedicated, runner-local account binding.</summary>
public sealed class CodexSubscriptionUsageProbe : ICodexQuotaProbe, IAsyncDisposable
{
    internal const string QualifiedVersion = "0.169.1";
    private static readonly TimeSpan JoinBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartupQuiescence = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(CodexQuotaReadRequest.Concurrency, CodexQuotaReadRequest.Concurrency);
    // A request or sweep owns both identities while the retained handle is absent.
    private sealed record Reservation(Guid BindingId, Child? Retained = null);
    private readonly Dictionary<string, Reservation> _homes = new(StringComparer.Ordinal);
    private readonly Func<ICodexPhoneHomeSettings> _settings;
    private readonly Func<ProcessStartInfo, Process?> _start;
    private readonly Action<Process> _kill;
    private readonly IReadOnlyList<string?>? _additionalInteractiveHomes;
    private readonly TimeSpan _budget;
    private readonly TimeProvider _time;
    private readonly ILogger<CodexSubscriptionUsageProbe> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _reaper;
    private int _disposed;

    public CodexSubscriptionUsageProbe(Func<ICodexPhoneHomeSettings> settings, ILogger<CodexSubscriptionUsageProbe> logger)
        : this(settings, Process.Start, TimeSpan.FromSeconds(25), logger)
    {
    }

    internal CodexSubscriptionUsageProbe(Func<ICodexPhoneHomeSettings> settings, Func<ProcessStartInfo, Process?> start,
        TimeSpan budget, ILogger<CodexSubscriptionUsageProbe> logger, Action<Process>? kill = null,
        IReadOnlyList<string?>? additionalInteractiveHomes = null, TimeProvider? time = null)
    {
        _settings = settings;
        _start = start;
        _kill = kill ?? (child => child.Kill(entireProcessTree: true));
        _additionalInteractiveHomes = additionalInteractiveHomes;
        _budget = budget;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    public bool Enabled => IsEnabled(_settings().CodexQuota);

    private static bool IsEnabled(CodexQuotaProbeSettings settings) =>
        settings.Enabled && settings.QualifiedVersion == QualifiedVersion
        && settings.Bindings is { Length: > 0 and <= CodexQuotaReadRequest.MaxEnrollments };

    public async Task<CodexQuotaReadResult> ReadAsync(CodexQuotaReadRequest request, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || !await _gate.WaitAsync(0, ct))
            return new(request, CodexQuotaReadStatus.Unavailable);

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
            deadline.CancelAfter(_budget);
            await SweepRetainedAsync();
            deadline.Token.ThrowIfCancellationRequested();
            return await ReadBindingAsync(request, deadline.Token, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(request, _stopping.IsCancellationRequested
                ? CodexQuotaReadStatus.Unavailable : CodexQuotaReadStatus.TimedOut);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CodexQuotaReadResult> ReadBindingAsync(CodexQuotaReadRequest request, CancellationToken deadline,
        CancellationToken ct)
    {
        var settings = _settings();
        if (!IsEnabled(settings.CodexQuota))
            return new(request, CodexQuotaReadStatus.Unavailable);

        var binding = FindBinding(settings.CodexQuota, request.BindingId);
        if (binding is null || binding.Generation != request.Generation)
            return new(request, CodexQuotaReadStatus.BindingSuperseded);
        var watch = Stopwatch.StartNew();
        var homeRoot = settings.CodexQuota.HomeRoot;
        var executable = settings.CodexQuota.Executable;
        string? reservedHome = null;
        Child? retained = null;
        CodexQuotaReadResult result;
        try
        {
            var start = CreateStartInfo(settings, binding, Environment.GetEnvironmentVariable("SystemRoot"),
                out var identity, _additionalInteractiveHomes);
            lock (_homes)
            {
                // A new generation changes the home, but cannot displace a live child.
                if (_homes.Count >= CodexQuotaReadRequest.MaxEnrollments || _homes.ContainsKey(identity)
                    || _homes.Values.Any(entry => entry.BindingId == binding.BindingId))
                    return new(request, CodexQuotaReadStatus.Unavailable);
                _homes.Add(identity, new Reservation(binding.BindingId));
                reservedHome = identity;
            }

            deadline.ThrowIfCancellationRequested();
            var process = _start(start) ?? throw new InvalidOperationException("Codex quota child did not start.");
            var child = new Child(process);
            retained = child;
            try
            {
                child.Exit = process.WaitForExitAsync();
                result = await ReadChildAsync(child, start.WorkingDirectory, binding, request, deadline);
            }
            finally
            {
                if (await StopAsync(child))
                    retained = null;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = new(request, CodexQuotaReadStatus.TimedOut);
        }
        catch (QuotaCredentialMissingException ex)
        {
            _logger.LogInformation("Quota binding {BindingId} generation {Generation}: {Reason}",
                request.BindingId, request.Generation, ex.Message);
            result = new(request, CodexQuotaReadStatus.Unavailable);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or JsonException or KeyNotFoundException or NotSupportedException
            or EntryPointNotFoundException or DllNotFoundException)
        {
            result = new(request, CodexQuotaReadStatus.Unavailable);
        }
        finally
        {
            if (reservedHome is not null)
                ReleaseHome(reservedHome, retained);
        }

        ct.ThrowIfCancellationRequested();
        var current = _settings().CodexQuota;
        if (!IsEnabled(current) || current.HomeRoot != homeRoot || current.Executable != executable
            || FindBinding(current, request.BindingId) != binding)
            result = new(request, CodexQuotaReadStatus.BindingSuperseded);
        if (retained is not null)
            result = new(request, CodexQuotaReadStatus.Unavailable);
        _logger.LogDebug("Standing Codex quota probe {Outcome} in {ElapsedMs} ms", result.Status, watch.ElapsedMilliseconds);
        return result;
    }

    private void ReleaseHome(string home, Child? retained)
    {
        lock (_homes)
        {
            if (retained is null)
            {
                _homes.Remove(home);
                return;
            }

            _homes[home] = _homes[home] with { Retained = retained };
            // Collection may be disabled before another request arrives.
            if (Volatile.Read(ref _disposed) == 0)
                _reaper ??= ReapPeriodicallyAsync(drainOnly: false, _stopping.Token);
        }
    }

    private async Task SweepRetainedAsync()
    {
        KeyValuePair<string, Reservation>[] retained;
        lock (_homes)
        {
            retained = _homes.Where(entry => entry.Value.Retained is not null).ToArray();
            foreach (var (home, reservation) in retained)
                _homes[home] = reservation with { Retained = null };
        }

        await Task.WhenAll(retained.Select(async entry =>
        {
            var child = entry.Value.Retained!;
            ReleaseHome(entry.Key, await StopAsync(child) ? null : child);
        }));
    }

    private async Task ReapPeriodicallyAsync(bool drainOnly, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(CleanupInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await SweepRetainedAsync();
                if (drainOnly && _homes.Count == 0)
                    return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _stopping.CancelAsync();
        // Wait for active requests to hand off any children that still need cleanup.
        for (var slot = 0; slot < CodexQuotaReadRequest.Concurrency; slot++)
            await _gate.WaitAsync();

        if (_reaper is not null)
            await _reaper;
        await SweepRetainedAsync();
        // Admission is closed and all other owners have joined. Only this loop can
        // touch the survivors, even after the stopping token is disposed.
        if (_homes.Count != 0)
            _reaper = ReapPeriodicallyAsync(drainOnly: true, CancellationToken.None);
        _stopping.Dispose();
    }

    private static CodexQuotaProbeBinding? FindBinding(CodexQuotaProbeSettings settings, Guid id)
    {
        var candidates = settings.Bindings.Where(b => b is not null && b.BindingId == id).Take(2).ToArray();
        return candidates.Length == 1 && !string.IsNullOrWhiteSpace(candidates[0].UserId)
            && !string.IsNullOrWhiteSpace(candidates[0].WorkspaceId) ? candidates[0] : null;
    }

    private sealed class Child(Process process)
    {
        public Process Process { get; } = process;
        public Task? Exit { get; set; }
        public Task PendingStdout { get; set; } = Task.CompletedTask;
        public Task Stderr { get; set; } = Task.CompletedTask;
    }

    private sealed class QuotaCredentialMissingException()
        : IOException("Standing Codex quota auth.json is missing.");

    private static async Task<CodexQuotaReadResult> ReadChildAsync(Child child, string home,
        CodexQuotaProbeBinding binding, CodexQuotaReadRequest request, CancellationToken ct)
    {
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = new AppServerReader(child.Process.StandardOutput, drain.Token);
        child.Stderr = child.Process.StandardError.BaseStream.CopyToAsync(Stream.Null, drain.Token);
        try
        {
            var input = child.Process.StandardInput.BaseStream;
            await SendAsync(input, """
                {"id":1,"method":"initialize","params":{"clientInfo":{"name":"antiphon-quota","version":"1"},"capabilities":{"experimentalApi":true,"explicitGatewayOauth":true}}}
                """, ct);
            var init = await reader.ReplyAsync(1);
            if (!QualifiedChild(init, home))
                return new(request, CodexQuotaReadStatus.Unavailable);
            await SendAsync(input, """{"method":"initialized"}""", ct);
            await SendAsync(input, """{"id":2,"method":"account/read","params":{"refreshToken":false}}""", ct);
            if (!Matches(await reader.ReplyAsync(2), binding))
                return new(request, CodexQuotaReadStatus.AccountUnverified);

            await SendAsync(input, """{"id":3,"method":"account/read","params":{"refreshToken":false}}""", ct);
            if (!Matches(await reader.ReplyAsync(3), binding) || reader.IdentityChanged)
                return new(request, CodexQuotaReadStatus.AccountUnverified);

            // The independent workspace startup task can publish after both replies.
            // If it does, confirm both identifiers again before asking for rate limits.
            if (await reader.WaitForStartupUpdateAsync())
            {
                await SendAsync(input, """{"id":6,"method":"account/read","params":{"refreshToken":false}}""", ct);
                if (!Matches(await reader.ReplyAsync(6), binding))
                    return new(request, CodexQuotaReadStatus.AccountUnverified);
            }
            if (reader.IdentityChanged)
                return new(request, CodexQuotaReadStatus.AccountUnverified);

            reader.IdentityEstablished = true;
            var (limits, confirmed) = await ReadConfirmedLimitsAsync(input, reader, 4, 5, binding, ct);
            if (confirmed && reader.TryRetryStartupUpdate())
            {
                if (limits is { } first && ReadString(first, "accountId") is { } owner && owner != binding.WorkspaceId)
                    return new(request, CodexQuotaReadStatus.AccountUnverified);

                // Discard the interrupted reading and verify a fresh exchange within the same deadline.
                await SendAsync(input, """{"id":7,"method":"account/read","params":{"refreshToken":false}}""", ct);
                if (!Matches(await reader.ReplyAsync(7), binding) || reader.IdentityChanged)
                    return new(request, CodexQuotaReadStatus.AccountUnverified);
                (limits, confirmed) = await ReadConfirmedLimitsAsync(input, reader, 8, 9, binding, ct);
            }

            input.Close();
            await reader.DrainAsync();
            await child.Exit!.WaitAsync(ct);
            await child.Stderr.WaitAsync(ct);
            if (child.Process.ExitCode != 0)
                return new(request, CodexQuotaReadStatus.Unavailable);

            // In 0.169.1 the backend accountId is the workspace. The server emits a
            // non-null ordinaryUsageAllowed only after BOTH backend IDs match its active
            // auth. Its boolean value is immaterial to ownership, including when false.
            if (!confirmed || reader.IdentityChanged || limits is not { } reading
                || ReadString(reading, "accountId") != binding.WorkspaceId
                || !reading.TryGetProperty("ordinaryUsageAllowed", out var proof)
                || proof.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new(request, CodexQuotaReadStatus.AccountUnverified);

            return ReadLimits(request, reading);
        }
        finally
        {
            child.PendingStdout = reader.PendingRead;
            drain.Cancel();
        }
    }

    private static async Task<(JsonElement? Limits, bool Confirmed)> ReadConfirmedLimitsAsync(Stream input,
        AppServerReader reader, int limitsId, int accountId, CodexQuotaProbeBinding binding, CancellationToken ct)
    {
        await SendAsync(input, $$$"""
            {"id":{{{limitsId}}},"method":"account/rateLimits/read","params":{"supportsLunaReserve":false,"excludeResetCreditDetails":true}}
            """, ct);
        var limits = await reader.ReplyOrInterruptionAsync(limitsId);
        await SendAsync(input, $$$"""{"id":{{{accountId}}},"method":"account/read","params":{"refreshToken":false}}""", ct);
        return (limits, Matches(await reader.ReplyAsync(accountId), binding));
    }

    private async Task<bool> StopAsync(Child child)
    {
        using var deadline = new CancellationTokenSource(JoinBudget);
        try
        {
            if (!child.Process.HasExited)
            {
                _kill(child.Process);
                // If the original observation failed, obtain a new one on the retained handle.
                var exit = child.Exit is { IsFaulted: false, IsCanceled: false } observed
                    ? observed : child.Process.WaitForExitAsync();
                await exit.WaitAsync(deadline.Token);
            }
            _ = child.Exit?.Exception;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or OperationCanceledException
            or NotSupportedException or AggregateException)
        {
            // CARD-2737: JoinBudget stays two seconds. A cancelled wait whose process has already
            // exited is a confirmed exit (the continuation was late). A child still running is retained.
            var exited = false;
            try { exited = child.Process.HasExited; }
            catch (Exception query) when (query is InvalidOperationException or Win32Exception or NotSupportedException) { }
            if (!exited)
            {
                _logger.LogWarning(
                    "Standing Codex quota child exit could not be confirmed ({FailureType}) exited=false",
                    ex.GetType().Name);
                return false;
            }

            _logger.LogWarning(
                "Standing Codex quota child had already exited when the join ended ({FailureType})",
                ex.GetType().Name);
        }

        try { await Task.WhenAll(child.PendingStdout, child.Stderr).WaitAsync(deadline.Token); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (InvalidDataException) { }
        catch (DecoderFallbackException) { }
        catch (ObjectDisposedException) { }
        finally { child.Process.Dispose(); }
        return true;
    }

    internal static ProcessStartInfo CreateStartInfo(ICodexPhoneHomeSettings settings, CodexQuotaProbeBinding binding,
        string? systemRoot, out string homeIdentity, IReadOnlyList<string?>? additionalInteractiveHomes = null)
    {
        var quota = settings.CodexQuota;
        if (!Path.IsPathFullyQualified(quota.HomeRoot) || !Path.IsPathFullyQualified(quota.Executable))
            throw new InvalidOperationException("Standing Codex quota paths must be absolute.");

        var home = Path.GetFullPath(Path.Combine(quota.HomeRoot, FormattableString.Invariant($"{binding.BindingId:N}-{binding.Generation}")));
        for (var directory = new DirectoryInfo(home); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Standing Codex quota home requires existing directories without links.");
        }

        var physicalHome = RequireRealDirectory(home);
        var homeIdentities = DirectoryIdentities(physicalHome).ToArray();
        homeIdentity = homeIdentities[0];
        // The operator accepts the pathname race between these metadata checks and the child's auth.json open.
        var quotaAuth = CodexQuotaCredentialMetadata.Read(Path.Combine(physicalHome, "auth.json"), followLink: false)
            ?? throw new QuotaCredentialMissingException();
        if (quotaAuth.LinkCount > 1)
            throw new InvalidOperationException("Standing Codex quota credential file has multiple links.");
        foreach (var interactive in (additionalInteractiveHomes ?? InteractiveHomes()).Prepend(settings.CodexHome))
        {
            if (string.IsNullOrWhiteSpace(interactive))
                continue;
            var (physicalPath, existingPrefix) = ResolveInteractiveHome(interactive);
            if (ContainsPath(interactive, home) || ContainsPath(home, interactive)
                || ContainsPath(physicalPath, physicalHome) || ContainsPath(physicalHome, physicalPath)
                || DirectoryIdentities(existingPrefix).Contains(homeIdentity)
                || (physicalPath == existingPrefix
                    && homeIdentities.Contains(RunnerWorkspaceNoFollowDelete.Identity(existingPrefix, directStore: true))))
                throw new InvalidOperationException("Standing Codex quota home overlaps an interactive home.");
            if (physicalPath == existingPrefix
                && CodexQuotaCredentialMetadata.Read(Path.Combine(physicalPath, "auth.json"), followLink: true) is { } interactiveAuth
                && quotaAuth.Identity == interactiveAuth.Identity)
                throw new InvalidOperationException("Standing Codex quota credential file overlaps an interactive credential file.");
        }

        var start = new ProcessStartInfo(quota.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = home,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false, true),
        };
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--listen");
        start.ArgumentList.Add("stdio://");
        start.Environment.Clear();
        start.Environment["CODEX_HOME"] = home;
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        if (!string.IsNullOrEmpty(systemRoot))
            start.Environment["SystemRoot"] = systemRoot;
        return start;
    }

    private static string?[] InteractiveHomes()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return [Environment.GetEnvironmentVariable("CODEX_HOME"),
            string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".codex")];
    }

    private static (string Path, string ExistingPrefix) ResolveInteractiveHome(string path)
    {
        // Relative homes depend on the interactive session's cwd. A parent segment
        // may cross a link before the filesystem evaluates it.
        if (!Path.IsPathFullyQualified(path) ||
            path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
            throw new InvalidOperationException("Standing Codex quota requires a provable interactive home.");

        var existing = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var missing = new Stack<string>();
        while (true)
        {
            try
            {
                // A dangling link still has attributes and then fails real-path resolution.
                _ = File.GetAttributes(existing);
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                missing.Push(Path.GetFileName(existing));
                existing = Path.GetDirectoryName(existing) ?? throw new IOException("Interactive home root is unavailable.");
            }
        }

        var real = RequireRealDirectory(existing);
        return (Path.Combine([real, .. missing]), real);
    }

    private static string RequireRealDirectory(string path) =>
        InProcessGitReads.GitRealPath(path) ?? throw new IOException("Codex home directory could not be resolved.");

    private static IEnumerable<string> DirectoryIdentities(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            yield return RunnerWorkspaceNoFollowDelete.Identity(directory.FullName, directStore: true);
    }

    private static bool ContainsPath(string ancestor, string descendant)
    {
        var relative = Path.GetRelativePath(ancestor, descendant);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool QualifiedChild(JsonElement reply, string home)
    {
        var userAgent = ReadString(reply, "userAgent");
        var firstSpace = userAgent?.IndexOf(' ') ?? -1;
        var product = firstSpace < 0 ? userAgent : userAgent![..firstSpace];
        return product?.EndsWith("/" + QualifiedVersion, StringComparison.Ordinal) == true
            && ReadString(reply, "codexHome") is { } actual && Path.IsPathFullyQualified(actual)
            && Path.GetRelativePath(home, actual) == ".";
    }

    private static bool Matches(JsonElement reply, CodexQuotaProbeBinding binding) =>
        ReadString(reply, "userId") == binding.UserId
        && reply.TryGetProperty("account", out var account) && ReadString(account, "type") == "chatgpt"
        && reply.TryGetProperty("workspaceRouting", out var routing)
        && ReadString(routing, "chatgptAccountId") == binding.WorkspaceId;

    private static CodexQuotaReadResult ReadLimits(CodexQuotaReadRequest request, JsonElement limits)
    {
        // The legacy single-bucket view can fall back to a non-Codex bucket.
        if (!limits.TryGetProperty("rateLimitsByLimitId", out var buckets) || buckets.ValueKind != JsonValueKind.Object
            || !buckets.TryGetProperty(CodexQuotaWindow.Bucket, out var codex)
            || ReadString(codex, "limitId") != CodexQuotaWindow.Bucket
            || !TryReadWindow(codex, "primary", out var primary)
            || !TryReadWindow(codex, "secondary", out var secondary))
            return new(request, CodexQuotaReadStatus.InvalidReading);

        var result = new CodexQuotaReadResult(request, CodexQuotaReadStatus.Observed, primary, secondary);
        return result.HasValidReadings ? result : new(request, CodexQuotaReadStatus.InvalidReading);
    }

    private static bool TryReadWindow(JsonElement bucket, string role, out CodexQuotaWindow? window)
    {
        window = null;
        if (!bucket.TryGetProperty(role, out var fields) || fields.ValueKind == JsonValueKind.Null)
            return true;
        if (fields.ValueKind != JsonValueKind.Object
            || !fields.TryGetProperty("usedPercent", out var used) || used.ValueKind != JsonValueKind.Number
            || !used.TryGetInt32(out var percent) || percent is < 0 or > 100
            || !fields.TryGetProperty("windowDurationMins", out var duration) || duration.ValueKind != JsonValueKind.Number
            || !duration.TryGetInt32(out var minutes) || minutes is <= 0 or > 7 * 24 * 60)
            return false;

        DateTimeOffset? resetsAt = null;
        if (fields.TryGetProperty("resetsAt", out var reset) && reset.ValueKind == JsonValueKind.Number
            && reset.TryGetInt64(out var epoch) && epoch is > 0 and <= 253402300799)
            resetsAt = DateTimeOffset.FromUnixTimeSeconds(epoch);
        window = new(minutes, 100 - percent, resetsAt);
        return true;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    private static async Task SendAsync(Stream output, string frame, CancellationToken ct)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n"), ct);
        await output.FlushAsync(ct);
    }

    internal sealed class AppServerReader(StreamReader input, CancellationToken ct)
    {
        private const int MaxFrames = 64;
        private const int MaxLineLength = 64 * 1024;
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _count;
        private int _frames;
        private bool _sawStartupUpdate;
        private bool _retryableStartupUpdate;
        private Task<string?>? _pendingLine;

        public bool IdentityEstablished { private get; set; }
        public bool IdentityChanged { get; private set; }
        public Task PendingRead => _pendingLine ?? Task.CompletedTask;

        public bool TryRetryStartupUpdate()
        {
            if (!_retryableStartupUpdate)
                return false;

            _retryableStartupUpdate = false;
            IdentityChanged = false;
            return true;
        }

        public async Task<JsonElement> ReplyAsync(int id) =>
            await ReplyOrInterruptionAsync(id) ?? throw new InvalidDataException("Expected a Codex quota result.");

        // Only the first limits read can be interrupted. Keep the change pending
        // until the account reply confirms both identities and authorizes a retry.
        internal async Task<JsonElement?> ReplyOrInterruptionAsync(int id)
        {
            while (await NextLineAsync() is { } line)
            {
                using var frame = JsonDocument.Parse(line);
                var payload = frame.RootElement;
                if (TryNotification(payload))
                    continue;
                if (!payload.TryGetProperty("id", out var replyId) || replyId.ValueKind != JsonValueKind.Number
                    || !replyId.TryGetInt32(out var received) || received != id || payload.TryGetProperty("method", out _))
                    throw new InvalidDataException("Unusable Codex quota reply.");
                if (payload.TryGetProperty("error", out var error))
                {
                    if (id == 4 && _retryableStartupUpdate && !payload.TryGetProperty("result", out _)
                        && error.ValueKind == JsonValueKind.Object
                        && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                        && code.TryGetInt64(out _) && ReadString(error, "message") is not null)
                        return null;
                    throw new InvalidDataException("Unusable Codex quota error.");
                }
                if (!payload.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Unusable Codex quota reply.");
                return result.Clone();
            }
            throw new EndOfStreamException("Codex quota reply ended early.");
        }

        public async Task<bool> WaitForStartupUpdateAsync()
        {
            if (_sawStartupUpdate)
                return false;

            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(StartupQuiescence);
            while (!_sawStartupUpdate && !IdentityChanged)
            {
                // Only time out the wait. The next protocol reply must consume the same
                // read, including any partial frame already read from the pipe.
                _pendingLine ??= ReadLineAsync();
                string? line;
                try { line = await _pendingLine.WaitAsync(window.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
                _pendingLine = null;
                if (line is null)
                    throw new EndOfStreamException("Codex quota stdout ended during startup.");
                using var frame = JsonDocument.Parse(line);
                if (!TryNotification(frame.RootElement))
                    throw new InvalidDataException("Unexpected Codex quota frame during startup.");
            }
            return _sawStartupUpdate;
        }

        private Task<string?> NextLineAsync()
        {
            var read = _pendingLine;
            _pendingLine = null;
            return read ?? ReadLineAsync();
        }

        public async Task DrainAsync()
        {
            while (await NextLineAsync() is { } line)
            {
                using var frame = JsonDocument.Parse(line);
                if (!TryNotification(frame.RootElement))
                    throw new InvalidDataException("Unexpected Codex quota frame.");
            }
        }

        private bool TryNotification(JsonElement payload)
        {
            if (payload.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Unusable Codex quota frame.");
            if (payload.TryGetProperty("id", out _) || payload.TryGetProperty("error", out _)
                || payload.TryGetProperty("result", out _) || ReadString(payload, "method") is not { } method)
                return false;
            if (method == "account/updated")
            {
                _retryableStartupUpdate = IdentityEstablished && !_sawStartupUpdate && !IdentityChanged;
                IdentityChanged |= IdentityEstablished || _sawStartupUpdate;
                _sawStartupUpdate = true;
            }
            else if (method == "account/login/completed")
            {
                _retryableStartupUpdate = false;
                IdentityChanged = true;
            }
            return true;
        }

        private async Task<string?> ReadLineAsync()
        {
            var line = new StringBuilder();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_offset == _count)
                {
                    _count = await input.ReadAsync(_buffer.AsMemory(), ct);
                    _offset = 0;
                    if (_count == 0)
                    {
                        if (line.Length != 0)
                            throw new InvalidDataException("Incomplete Codex quota frame.");
                        return null;
                    }
                }

                var lf = Array.IndexOf(_buffer, '\n', _offset, _count - _offset);
                var end = lf < 0 ? _count : lf;
                if (line.Length + end - _offset > MaxLineLength)
                    throw new InvalidDataException("Oversized Codex quota frame.");
                line.Append(_buffer, _offset, end - _offset);
                _offset = end;
                if (lf < 0)
                    continue;
                _offset++;
                if (++_frames > MaxFrames)
                    throw new InvalidDataException("Too many Codex quota frames.");
                return line.ToString();
            }
        }
    }
}
