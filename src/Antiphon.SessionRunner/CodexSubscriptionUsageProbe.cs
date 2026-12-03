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
public sealed class CodexSubscriptionUsageProbe
{
    internal const string QualifiedVersion = "0.169.1";
    private static readonly TimeSpan JoinBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartupQuiescence = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim _gate = new(CodexQuotaReadRequest.Concurrency, CodexQuotaReadRequest.Concurrency);
    // A null entry owns the home while a request is active. A child entry retains exit custody.
    private readonly Dictionary<string, Child?> _homes = new(StringComparer.Ordinal);
    private readonly Func<PhoneHomeSettings> _settings;
    private readonly Func<ProcessStartInfo, Process?> _start;
    private readonly Action<Process> _kill;
    private readonly IReadOnlyList<string?>? _additionalInteractiveHomes;
    private readonly TimeSpan _budget;
    private readonly ILogger<CodexSubscriptionUsageProbe> _logger;

    public CodexSubscriptionUsageProbe(IOptionsMonitor<PhoneHomeSettings> settings, ILogger<CodexSubscriptionUsageProbe> logger)
        : this(() => settings.CurrentValue, Process.Start, TimeSpan.FromSeconds(25), logger)
    {
    }

    internal CodexSubscriptionUsageProbe(Func<PhoneHomeSettings> settings, Func<ProcessStartInfo, Process?> start,
        TimeSpan budget, ILogger<CodexSubscriptionUsageProbe> logger, Action<Process>? kill = null,
        IReadOnlyList<string?>? additionalInteractiveHomes = null)
    {
        _settings = settings;
        _start = start;
        _kill = kill ?? (child => child.Kill(entireProcessTree: true));
        _additionalInteractiveHomes = additionalInteractiveHomes;
        _budget = budget;
        _logger = logger;
    }

    public bool Enabled => IsEnabled(_settings().CodexQuota);

    private static bool IsEnabled(CodexQuotaProbeSettings settings) =>
        settings.Enabled && settings.QualifiedVersion == QualifiedVersion
        && settings.Bindings is { Length: > 0 and <= CodexQuotaReadRequest.MaxEnrollments };

    public async Task<CodexQuotaReadResult> ReadAsync(CodexQuotaReadRequest request, CancellationToken ct)
    {
        var settings = _settings();
        if (!IsEnabled(settings.CodexQuota))
            return new(request, CodexQuotaReadStatus.Unavailable);

        var binding = FindBinding(settings.CodexQuota, request.BindingId);
        if (binding is null || binding.Generation != request.Generation)
            return new(request, CodexQuotaReadStatus.BindingSuperseded);
        if (!await _gate.WaitAsync(0, ct))
            return new(request, CodexQuotaReadStatus.Unavailable);

        var watch = Stopwatch.StartNew();
        var homeRoot = settings.CodexQuota.HomeRoot;
        var executable = settings.CodexQuota.Executable;
        string? reservedHome = null;
        Child? retained = null;
        CodexQuotaReadResult result;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_budget);
            var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
            var start = CreateStartInfo(settings, binding, systemRoot, out var identity, _additionalInteractiveHomes);
            lock (_homes)
            {
                if (_homes.TryGetValue(identity, out retained) && retained is null)
                    return new(request, CodexQuotaReadStatus.Unavailable);
                _homes[identity] = null;
                reservedHome = identity;
            }

            if (retained is not null)
            {
                if (!await StopAsync(retained))
                    return new(request, CodexQuotaReadStatus.Unavailable);
                retained = null;
                // Recheck the launch path after the join, during which the home could have changed.
                start = CreateStartInfo(settings, binding, systemRoot, out var currentIdentity, _additionalInteractiveHomes);
                if (currentIdentity != identity)
                    return new(request, CodexQuotaReadStatus.Unavailable);
            }

            deadline.Token.ThrowIfCancellationRequested();
            var process = _start(start) ?? throw new InvalidOperationException("Codex quota child did not start.");
            var child = new Child(process);
            retained = child;
            try
            {
                child.Exit = process.WaitForExitAsync();
                result = await ReadChildAsync(child, start.WorkingDirectory, binding, request, deadline.Token);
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
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or JsonException or KeyNotFoundException or NotSupportedException
            or EntryPointNotFoundException or DllNotFoundException)
        {
            result = new(request, CodexQuotaReadStatus.Unavailable);
        }
        finally
        {
            if (reservedHome is not null)
            {
                lock (_homes)
                {
                    if (retained is null)
                        _homes.Remove(reservedHome);
                    else
                        _homes[reservedHome] = retained;
                }
            }
            _gate.Release();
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
            await SendAsync(input, """
                {"id":4,"method":"account/rateLimits/read","params":{"supportsLunaReserve":false,"excludeResetCreditDetails":true}}
                """, ct);
            var limits = await reader.ReplyAsync(4);
            await SendAsync(input, """{"id":5,"method":"account/read","params":{"refreshToken":false}}""", ct);
            var confirmed = Matches(await reader.ReplyAsync(5), binding);

            input.Close();
            await reader.DrainAsync();
            await child.Exit!.WaitAsync(ct);
            await child.Stderr.WaitAsync(ct);
            if (child.Process.ExitCode != 0)
                return new(request, CodexQuotaReadStatus.Unavailable);

            // In 0.169.1 the backend accountId is the workspace. The server emits a
            // non-null ordinaryUsageAllowed only after BOTH backend IDs match its active
            // auth. Its boolean value is immaterial to ownership, including when false.
            if (!confirmed || reader.IdentityChanged || ReadString(limits, "accountId") != binding.WorkspaceId
                || !limits.TryGetProperty("ordinaryUsageAllowed", out var proof)
                || proof.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new(request, CodexQuotaReadStatus.AccountUnverified);

            return ReadLimits(request, limits);
        }
        finally
        {
            child.PendingStdout = reader.PendingRead;
            drain.Cancel();
        }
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
            _logger.LogError("Standing Codex quota child exit could not be confirmed ({FailureType})", ex.GetType().Name);
            return false;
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

    internal static ProcessStartInfo CreateStartInfo(PhoneHomeSettings settings, CodexQuotaProbeBinding binding,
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
        var quotaAuth = CodexQuotaCredentialMetadata.Read(Path.Combine(physicalHome, "auth.json"), followLink: false);
        if (quotaAuth is { LinkCount: > 1 })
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
            if (quotaAuth is { } credential && physicalPath == existingPrefix
                && CodexQuotaCredentialMetadata.Read(Path.Combine(physicalPath, "auth.json"), followLink: true) is { } interactiveAuth
                && credential.Identity == interactiveAuth.Identity)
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

    private sealed class AppServerReader(StreamReader input, CancellationToken ct)
    {
        private const int MaxFrames = 64;
        private const int MaxLineLength = 64 * 1024;
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _count;
        private int _frames;
        private bool _sawStartupUpdate;
        private Task<string?>? _pendingLine;

        public bool IdentityEstablished { private get; set; }
        public bool IdentityChanged { get; private set; }
        public Task PendingRead => _pendingLine ?? Task.CompletedTask;

        public async Task<JsonElement> ReplyAsync(int id)
        {
            while (await NextLineAsync() is { } line)
            {
                using var frame = JsonDocument.Parse(line);
                var payload = frame.RootElement;
                if (TryNotification(payload))
                    continue;
                if (!payload.TryGetProperty("id", out var replyId) || replyId.ValueKind != JsonValueKind.Number
                    || !replyId.TryGetInt32(out var received) || received != id || payload.TryGetProperty("error", out _)
                    || !payload.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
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
            if (payload.TryGetProperty("id", out _) || ReadString(payload, "method") is not { } method)
                return false;
            if (method == "account/updated")
            {
                IdentityChanged |= IdentityEstablished || _sawStartupUpdate;
                _sawStartupUpdate = true;
            }
            else if (method == "account/login/completed")
            {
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
