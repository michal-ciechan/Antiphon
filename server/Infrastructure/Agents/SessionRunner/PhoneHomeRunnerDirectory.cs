using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class PhoneHomeRunnerDirectory : IPhoneHomeRunnerDirectory, IPhoneHomeRecoveryDirectory, IRunnerEligibilitySnapshotSource, IHostedService
{
    public const string LocalRunnerId = PhoneHomeProtocol.LocalRunnerId;
    internal const string RegistrationBusy = "phone_home_registration_busy";
    private const int RegistrationLockTimeoutMs = 50;

    private readonly ISessionRunnerClient _local;
    private readonly PhoneHomeRunnerSettings _settings;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly PendingRunnerSessionInventory _pendingInventory;
    private readonly object _gate = new();
    private readonly Dictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunnerSlot> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<PhoneHomeLiveConnection, Task> _supersededCleanups = new();
    private bool _stopping;
    private readonly object _desktopGate = new();
    private readonly DesktopCapabilitiesSnapshot _desktopSnapshot = new();
    private readonly DesktopRunnerHostPollClient? _desktopHostPoll;
    // Both pages normally refresh every 15 seconds. A silent runner gets probes at 10s then 15s.
    private const int PageRefreshSeconds = 15;
    private readonly RunnerHostPollBackoff _desktopCapabilityBackoff;
    private readonly RunnerHostPollBackoff _desktopListBackoff;
    private readonly ILogger _logger;
    private readonly Antiphon.Server.Application.Services.RemoteSpillCourier? _spills;
    private readonly IRunnerEligibilityObserver? _observer;
    private readonly IAgentKindIntegrations _kindIntegrations;
    private readonly bool _desktopRunnerOff;
    private readonly IHostStatsRecorder? _hostStats;
    private int _desktopRunnerOffLogged;
    public DateTimeOffset CodexCliEvidenceNow => _clock.GetUtcNow();

    public PhoneHomeRunnerDirectory(
        ISessionRunnerClient local,
        IOptions<PhoneHomeRunnerSettings> settings,
        IServiceScopeFactory scopes,
        TimeProvider clock,
        // CARD-0604 G-21: absent, a remote spill is typed whole rather than written anywhere.
        Antiphon.Server.Application.Services.RemoteSpillCourier? spills = null,
        ILogger<PhoneHomeRunnerDirectory>? inventoryLogger = null,
        IRunnerEligibilityObserver? observer = null,
        DesktopRunnerHostPollClient? desktopHostPoll = null,
        IAgentKindIntegrations? kindIntegrations = null,
        // GitHub #184: a review-only host has no session runner; the desktop row is absent and never probed.
        bool desktopRunnerOff = false,
        IHostStatsRecorder? hostStats = null)
    {
        _hostStats = hostStats;
        _desktopRunnerOff = desktopRunnerOff;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _observer = observer;
        _spills = spills;
        _local = local;
        _settings = settings.Value;
        _scopes = scopes;
        _clock = clock;
        _desktopHostPoll = desktopHostPoll;
        _desktopCapabilityBackoff = new(clock, PageRefreshSeconds);
        _desktopListBackoff = new(clock, PageRefreshSeconds);
        _logger = inventoryLogger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PhoneHomeRunnerDirectory>.Instance;
        _pendingInventory = new PendingRunnerSessionInventory(scopes, clock, _logger);
        if (_settings.Enabled)
        {
            if (PhoneHomeRunnerCatalog.UsesMap(_settings))
                _logger.LogWarning("PhoneHomeRunner singleton keys are ignored because PhoneHomeRunner:Runners is set.");
            foreach (var resolved in PhoneHomeRunnerCatalog.Configured(_settings))
                _slots[resolved.Id] = new RunnerSlot { Id = resolved.Id, Entry = resolved.Entry };
        }
    }

    public ISessionRunnerClient Local => _local;

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_gate)
        {
            _stopping = true;
            pending = _supersededCleanups.Values.ToArray();
        }
        return Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    /// <summary>CARD-0726 TD-4: the observer <c>Program</c> passed. Tests prove the wire; nothing else reads it.</summary>
    internal IRunnerEligibilityObserver? Observer => _observer;

    public IReadOnlyList<RunnerEligibilitySnapshot> Snapshots()
    {
        (string Id, PhoneHomeRunnerEntry Entry)[] configured;
        lock (_gate)
            configured = _slots.Values.Select(slot => (slot.Id, slot.Entry)).ToArray();
        var rows = new List<RunnerEligibilitySnapshot>(configured.Length);
        foreach (var (id, entry) in configured)
        {
            var status = Status(id);
            var display = string.IsNullOrWhiteSpace(entry.DisplayName) ? id : entry.DisplayName;
            lock (_gate)
            {
                var slot = _slots[id];
                rows.Add(new RunnerEligibilitySnapshot(
                    id, display, entry.Enabled, status.DispatchEligible,
                    slot.FailedRecoveries > 0 ? slot.LastDisconnect?.Reason : status.DisconnectReason,
                    status.LastDisconnectAtUtc, status.Reconnects) { FailedRecoveries = slot.FailedRecoveries });
            }
        }

        return rows;
    }

    private void Notify(string runnerId)
    {
        if (_observer is null)
            return;
        try
        {
            _observer.Changed(runnerId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Runner eligibility observer failed for {RunnerId}", runnerId);
        }
    }

    public IReadOnlyList<string> KnownRunnerIds
    {
        get
        {
            var ids = new List<string> { LocalRunnerId };
            ids.AddRange(_slots.Keys);
            return ids;
        }
    }

    internal IReadOnlyList<string> RemoteRunnerIds
    {
        get
        {
            lock (_gate)
                return _slots.Keys.ToArray();
        }
    }

    public Guid? GetLiveStoreId(string? runnerId)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || !_slots.TryGetValue(runnerId, out var slot))
            return null;
        PhoneHomeLiveConnection? expired;
        Guid? storeId;
        lock (_gate)
        {
            var live = ReadSnapshot(slot, out expired);
            storeId = live?.RunnerStoreId ?? slot.StoreId;
        }

        if (expired is not null)
            ReportLeaseExpired(slot.Id, expired);
        return storeId;
    }

    /// <summary>
    /// CARD-0727 D-7. <see cref="Resolve"/>, then a refusal when the slot is draining or retired.
    /// A desktop id and a missing id keep <see cref="Resolve"/>'s answer.
    /// </summary>
    public ISessionRunnerClient ResolveForNewWork(string? runnerId)
    {
        // A rebuilt directory has the row and no socket. The drain refusal has to win over
        // "unavailable", or a restart would report a drained runner as merely offline.
        var state = DrainState(runnerId);
        if (state?.RetiredAt is not null)
            throw new ServiceUnavailableException(
                $"Phone-home runner '{runnerId}' is retired.", PhoneHomeProblemTypes.RunnerRetired);
        if (state is { Draining: true })
            throw new ServiceUnavailableException(
                $"Phone-home runner '{runnerId}' is draining.", PhoneHomeProblemTypes.RunnerDraining);
        return Resolve(runnerId);
    }

    public ISessionRunnerClient Resolve(string? runnerId) =>
        ResolveAvailable(runnerId, out var refusal)
        ?? throw new ServiceUnavailableException(refusal!, PhoneHomeProblemTypes.Unavailable);

    public IRunnerHostPollClient? TryResolveForPolling(string? runnerId)
    {
        // GitHub #184 follow-up: with no session runner, a poller (host-load history, host stats) gets no desktop client.
        if (_desktopRunnerOff && (string.IsNullOrWhiteSpace(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId)))
            return null;
        var runner = ResolveAvailable(runnerId, out _);
        return ReferenceEquals(runner, _local) && _desktopHostPoll is not null ? _desktopHostPoll : runner;
    }

    public bool TryApplyHostPollResult(string runnerId, long? epoch, Action apply)
    {
        if (epoch is null)
        {
            apply();
            return true;
        }

        lock (_gate)
        {
            // Registration and socket publication use this same lock. A reply can have
            // completed on its original socket even though that epoch no longer owns the slot.
            if (!_slots.TryGetValue(runnerId, out var slot) || slot.Epoch != epoch || slot.Live?.Epoch != epoch)
                return false;
            apply();
            return true;
        }
    }

    private ISessionRunnerClient? ResolveAvailable(string? runnerId, out string? refusal)
    {
        refusal = null;
        if (string.IsNullOrWhiteSpace(runnerId) || runnerId == LocalRunnerId || RunnerRequestIntent.IsDesktopAlias(runnerId))
            return _local;
        var live = SnapshotLive(runnerId);
        // CARD-0679 D-6 (card ask 2): the socket can close before the connect route records the
        // end; a client on it would only fail its first request.
        switch (live)
        {
            case null:
                refusal = "Phone-home runner is unavailable.";
                return null;
            case { DispatchEligible: false }:
                refusal = "Phone-home runner has not completed recovery.";
                return null;
            case { SocketOpen: false }:
                refusal = "Phone-home runner connection is closed.";
                return null;
            default:
                return new PhoneHomeRunnerClient(live, _spills, () => IsCurrent(live));
        }
    }

    public async Task<RunnerProviderAuthDto?> RequestProviderAuthAsync(
        string runnerId, string provider, CancellationToken ct)
    {
        if (!_slots.TryGetValue(runnerId, out var slot) || !slot.Entry.Enabled)
            throw new ConflictException("Phone-home runner is unavailable.", PhoneHomeProblemTypes.Unavailable);
        try
        {
            return await Resolve(runnerId).GetProviderAuthAsync(provider, ct);
        }
        catch (ServiceUnavailableException)
        {
            throw new ConflictException("Phone-home runner is unavailable.", PhoneHomeProblemTypes.Unavailable);
        }
        catch (ConflictException ex) when (ex.Code == PhoneHomeProblemTypes.UnsupportedOperation)
        {
            throw new ConflictException("The runner does not support provider authentication probes.",
                PhoneHomeProblemTypes.UnsupportedOperation);
        }
    }

    public async Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
        await GetBindingAsync(sessionId, ct) is SessionRunnerBinding.Remote remote ? remote.Owner : null;

    /// <summary>
    /// CARD-0679 D-3: how many binding reads this directory has run, so a test can see the
    /// recovery pump's owner cache doing its job.
    /// </summary>
    internal long BindingLookups => Interlocked.Read(ref _bindingLookups);

    private long _bindingLookups;

    public async Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct)
    {
        Interlocked.Increment(ref _bindingLookups);
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.RunnerId, s.RunnerStoreId, s.RunnerCwd })
            .TagWith("rt.runner-binding")
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return SessionRunnerBinding.Missing.Instance;
        if (row.RunnerId is null || row.RunnerStoreId is null || row.RunnerCwd is null)
            return SessionRunnerBinding.Local.Instance;
        return new SessionRunnerBinding.Remote(new SessionRunnerOwner(row.RunnerId, row.RunnerStoreId.Value, row.RunnerCwd));
    }

    public async Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ISessionRunnerClient client = _local;
        if (!string.IsNullOrWhiteSpace(runnerId) && runnerId != LocalRunnerId)
        {
            var live = SnapshotLive(runnerId);
            if (live is null || !live.DispatchEligible || live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
                return new RunnerInventory.Unavailable(RunnerInventoryReasons.PhoneHomeUnavailable);
            client = new PhoneHomeRunnerClient(live, _spills);
        }
        try
        {
            return new RunnerInventory.Available(await client.ListAsync(ct));
        }
        catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
        {
            _logger.LogWarning("Runner {RunnerId} unavailable at inventory deadline",
                string.IsNullOrWhiteSpace(runnerId) ? LocalRunnerId : runnerId);
            return new RunnerInventory.Unavailable("timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RunnerInventory.Unavailable(ex.Message);
        }
    }

    public bool AuthenticateSecret(string? provided)
    {
        if (_slots.Count != 1)
            return false;
        return AuthenticateSecret(_slots.Keys.First(), provided);
    }

    public bool AuthenticateSecret(string? runnerId, string? provided)
    {
        if (!_settings.Enabled || string.IsNullOrEmpty(provided) || string.IsNullOrWhiteSpace(runnerId))
            return false;
        if (!_slots.TryGetValue(runnerId, out var slot) || !slot.Entry.Enabled || string.IsNullOrEmpty(slot.Entry.SharedSecret))
            return false;
        var expected = System.Text.Encoding.UTF8.GetBytes(slot.Entry.SharedSecret);
        var actual = System.Text.Encoding.UTF8.GetBytes(provided);
        if (expected.Length != actual.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public PhoneHomeRegistrationResponse Register(PhoneHomeRegistrationRequest request)
    {
        if (request.ProtocolVersion != PhoneHomeProtocol.Version)
            throw new ConflictException("Unsupported phone-home protocol version.", PhoneHomeProblemTypes.ProtocolVersion);
        if (!_slots.TryGetValue(request.RunnerId, out var slot) || !slot.Entry.Enabled)
            throw new ConflictException("Runner id is not allowed.", PhoneHomeProblemTypes.RunnerMismatch);
        var registeredPlatform = RunnerPlatformWire.Normalize(request.Platform);
        var reportedPlatform = RunnerPlatformWire.Normalize(request.Capabilities?.Platform);
        var platform = reportedPlatform ?? registeredPlatform;
        var supportsWindow = request.Capabilities?.Features?.Contains(
            PhoneHomeEventWindowOptions.Capability, StringComparer.Ordinal) == true;

        if (!Monitor.TryEnter(_gate, RegistrationLockTimeoutMs))
            throw new ServiceUnavailableException("Runner registration is busy. Retry shortly.", RegistrationBusy);
        try
        {
            ThrowIfStopping();
            if (slot.State?.RetiredAt is not null)
                throw new ConflictException(
                    $"Runner '{request.RunnerId}' is retired until its drain is cleared.",
                    PhoneHomeProblemTypes.RunnerRetired);
            if (request.Capacity < 1 || request.Capacity > slot.Entry.MaxCapacity)
                throw new ConflictException(
                    $"Phone-home capacity must be between 1 and {slot.Entry.MaxCapacity}.",
                    PhoneHomeProblemTypes.Capacity);
            if (registeredPlatform is not null && reportedPlatform is not null
                && !string.Equals(registeredPlatform, reportedPlatform, StringComparison.Ordinal))
                throw new ConflictException(
                    $"Runner '{request.RunnerId}' registration platform {registeredPlatform} disagrees with capabilities {reportedPlatform}.",
                    RunnerPlatformProblems.Conflict);
            var now = _clock.GetUtcNow();
            var lease = TimeSpan.FromSeconds(_settings.LeaseSeconds);
            if (slot.StoreId is { } store && store != request.RunnerStoreId)
            {
                // CARD-0953: only an explicit retirement clear authorizes a replacement store.
                // Keep the old binding while any connection or lease can still own this identity.
                if (!slot.StoreReplacementAuthorized || slot.Live is not null
                    || slot.LeaseUntil > now
                    || slot.LastDisconnect is { } disconnected && disconnected.AtUtc.Add(lease) > now)
                    throw new ConflictException("Runner store identity does not match the live binding.", PhoneHomeProblemTypes.StoreMismatch);
            }
            if (slot.BootId is { } currentBoot
                && currentBoot != Guid.Empty
                && currentBoot != request.ProcessBootId
                && (slot.Live is { } liveOwner && !liveOwner.IsLeaseExpired(lease)
                    || slot.LeaseUntil > now))
            {
                throw new ConflictException("A competing boot cannot replace an unexpired owner.", PhoneHomeProblemTypes.BootConflict);
            }
            if (slot.Live is { } live && !live.IsLeaseExpired(lease))
            {
                if (live.ProcessBootId != request.ProcessBootId)
                    throw new ConflictException("A competing boot cannot replace an unexpired owner.", PhoneHomeProblemTypes.BootConflict);
            }

            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            // CARD-0604 CP-6a: the epoch is minted HERE, not at AcceptConnect, so the registration
            // response can hand the runner the same number the server will stamp on its own frames.
            // A runner that numbers its own connections desynchronises the moment either process
            // restarts alone, and both receive loops then drop every frame in silence.
            var epoch = ++slot.Epoch;
            var limits = _settings.Limits;
            var window = supportsWindow
                ? new PhoneHomeEventWindowOptions(1, limits.MaxPendingEvents, limits.MaxPendingEventBytes) : null;
            window?.Validate();
            _tickets[ticket] = new Ticket(
                ticket, request.RunnerId, request.RunnerStoreId, request.ProcessBootId,
                now.AddSeconds(_settings.TicketTtlSeconds),
                request.Capacity, platform, request.Capabilities, epoch, limits, window);
            slot.StoreId = request.RunnerStoreId;
            slot.BootId = request.ProcessBootId;
            slot.StoreReplacementAuthorized = false;
            slot.LeaseUntil = now.AddSeconds(_settings.LeaseSeconds);
            slot.RegisteredPlatform = platform;
            slot.PlatformObservedAt = platform is null ? slot.PlatformObservedAt : now;
            slot.Capabilities = request.Capabilities ?? slot.Capabilities;
            slot.CodexCli = request.Capabilities is { } caps
                ? new(caps.CodexCliVersion, caps.CodexCliVersionCheckedAtUtc,
                    caps.CodexCliVersionError, caps.CodexCliLauncherFingerprint) : null;
            slot.RegisteredCapacity = request.Capacity;
            int? advertisedDeadline = _settings.HeartbeatDeadlineSeconds > 0 ? _settings.HeartbeatDeadlineSeconds : null;
            return new PhoneHomeRegistrationResponse(
                ticket, now.AddSeconds(_settings.TicketTtlSeconds), request.RunnerStoreId, request.ProcessBootId, epoch, window,
                advertisedDeadline) { MaxMessageUtf8Bytes = limits.MaxMessageUtf8Bytes };
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public void PeekTicket(string runnerId, string ticketValue)
    {
        lock (_gate)
        {
            if (!_tickets.TryGetValue(ticketValue, out var ticket))
                throw new ConflictException("Connection ticket is invalid.", PhoneHomeProblemTypes.InvalidTicket);
            ValidateTicket(runnerId, ticket);
        }
    }

    public Task<PhoneHomeLiveConnection> AcceptConnectAsync(
        string runnerId, string ticketValue, System.Net.WebSockets.WebSocket socket)
    {
        PhoneHomeLiveConnection connection;
        TaskCompletionSource? startCleanup = null;
        lock (_gate)
        {
            ThrowIfStopping();
            if (!_tickets.Remove(ticketValue, out var ticket))
                throw new ConflictException("Connection ticket is invalid.", PhoneHomeProblemTypes.InvalidTicket);
            ValidateTicket(runnerId, ticket);

            if (!_slots.TryGetValue(runnerId, out var slot))
                throw new ConflictException("Connection ticket is invalid.", PhoneHomeProblemTypes.InvalidTicket);
            var previous = slot.Live;
            if (previous is not null)
            {
                RecordDisconnect(slot, previous, "superseded");
                previous.DispatchEligible = false;
            }
            // The ticket already carries the epoch the runner was told at registration.
            var epoch = ticket.Epoch;
            var deadline = _settings.HeartbeatDeadlineSeconds > 0
                ? TimeSpan.FromSeconds(_settings.HeartbeatDeadlineSeconds)
                : (TimeSpan?)null;
            connection = new PhoneHomeLiveConnection(
                runnerId, ticket.RunnerStoreId, ticket.ProcessBootId, epoch, socket, ticket.Limits, _clock,
                ticket.Capacity, ticket.Platform, ticket.Capabilities, slot.Entry.MaxCapacity,
                RecordHeartbeatCapacityChangeAsync, ObserveCodexCli, ticket.EventWindow, ObserveRepositoryMaintenance,
                closeLogger: _logger,
                heartbeatDeadline: deadline,
                hostStatsObserved: _hostStats is null ? null : ObserveHeartbeatHostStats);
            slot.Live = connection;
            slot.LeaseUntil = _clock.GetUtcNow().AddSeconds(_settings.LeaseSeconds);
            slot.Reconnects++;

            if (previous is not null)
            {
                // Enroll the close with shutdown before releasing the publication gate.
                startCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _supersededCleanups.Add(previous, CloseSupersededAsync(previous, startCleanup.Task));
            }
        }

        if (startCleanup is not null)
        {
            // Closing can resume the old endpoint in Disconnect. The new endpoint can begin
            // receiving as soon as this returns, even if that close is still pending.
            startCleanup.SetResult();
            Notify(runnerId);
        }
        return Task.FromResult(connection);
    }

    private async Task CloseSupersededAsync(PhoneHomeLiveConnection connection, Task start)
    {
        await start.ConfigureAwait(false);
        try { await connection.DisposeAsync("superseded"); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to close superseded runner {RunnerId} epoch {Epoch}",
                connection.RunnerId, connection.Epoch);
        }
        finally
        {
            lock (_gate)
                _supersededCleanups.Remove(connection);
        }
    }

    // Caller holds _gate.
    private void ThrowIfStopping()
    {
        if (_stopping)
            throw new ServiceUnavailableException("Runner registration is busy. Retry shortly.", RegistrationBusy);
    }

    public void MarkRecovered(PhoneHomeLiveConnection? connection)
    {
        if (connection is null)
            return;
        var flipped = false;
        lock (_gate)
        {
            if (!_slots.TryGetValue(connection.RunnerId, out var slot) || !ReferenceEquals(slot.Live, connection)
                || !connection.SocketOpen || connection.Closed.IsCancellationRequested)
                return;
            if (!connection.DispatchEligible)
            {
                connection.DispatchEligible = true;
                flipped = true;
            }
            slot.LastRecovered = connection;
            slot.FailedRecoveries = 0;
        }

        if (flipped)
            Notify(connection.RunnerId);
    }

    /// <summary>
    /// A heartbeat can renew an expired connection, but cannot vouch for its inventory or event
    /// backlog. The recovery pump checks this before catch-up and again when publishing recovery.
    /// Initial connection recovery keeps its existing catch-up-before-live-events contract.
    /// </summary>
    internal bool CanRecoverLease(PhoneHomeLiveConnection connection)
    {
        lock (_gate)
            return CanRecoverLeaseUnderLock(connection);
    }

    private bool CanRecoverLeaseUnderLock(PhoneHomeLiveConnection connection) =>
        LeaseRecoveryRefusalUnderLock(connection) is null;

    /// <summary>
    /// CARD-1964 L4: why <see cref="CanRecoverLease"/> refuses <paramref name="connection"/> (the
    /// first failing check, in its order), or null when it would not.
    /// </summary>
    internal string? LeaseRecoveryRefusal(PhoneHomeLiveConnection connection)
    {
        lock (_gate)
            return LeaseRecoveryRefusalUnderLock(connection);
    }

    private string? LeaseRecoveryRefusalUnderLock(PhoneHomeLiveConnection connection)
    {
        if (!_slots.TryGetValue(connection.RunnerId, out var slot) || !ReferenceEquals(slot.Live, connection))
            return "replaced";
        if (slot.Epoch != connection.Epoch)
            return "epoch_changed";
        if (!slot.Entry.Enabled)
            return "disabled";
        if (!connection.SocketOpen)
            return "socket_closed";
        if (connection.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
            return "lease_expired";
        if (connection.LastDisconnectReason is not null)
            return "disconnected";
        if (connection.PendingEvents != 0)
            return "pending_events";
        if (slot.State is { Draining: true })
            return "draining";
        if (slot.State?.RetiredAt is not null)
            return "retired";
        return null;
    }

    internal bool TryRecoverLease(PhoneHomeLiveConnection connection) => TryRecoverLease(connection, out _);

    /// <summary>CARD-1964 L4: <paramref name="refusal"/> names the check that refused, when one did.</summary>
    internal bool TryRecoverLease(PhoneHomeLiveConnection connection, out string? refusal)
    {
        var flipped = false;
        lock (_gate)
        {
            // Registration, replacement, drain or lease expiry can race the awaited inventory.
            refusal = LeaseRecoveryRefusalUnderLock(connection);
            if (refusal is not null)
                return false;
            if (!connection.DispatchEligible)
            {
                connection.DispatchEligible = true;
                flipped = true;
            }
            _slots[connection.RunnerId].LastRecovered = connection;
        }
        if (flipped)
            Notify(connection.RunnerId);
        return true;
    }

    private void ValidateTicket(string runnerId, Ticket ticket)
    {
        var now = _clock.GetUtcNow();
        if (!_slots.TryGetValue(ticket.RunnerId, out var slot)
            || ticket.ExpiresAtUtc < now
            || !string.Equals(ticket.RunnerId, runnerId, StringComparison.Ordinal)
            || ticket.RunnerStoreId != slot.StoreId
            || ticket.ProcessBootId != slot.BootId || ticket.Epoch != slot.Epoch)
            throw new ConflictException("Connection ticket is bound, expired, or already used.", PhoneHomeProblemTypes.InvalidTicket);
    }

    /// <summary>
    /// CARD-0679 D-1: the first reason recorded for a connection wins; the directory keeps the
    /// current connection's reason as <see cref="PhoneHomeRunnerStatusDto.DisconnectReason"/>.
    /// </summary>
    public void Disconnect(PhoneHomeLiveConnection connection, string reason)
    {
        var dropped = false;
        lock (_gate)
        {
            if (!_slots.TryGetValue(connection.RunnerId, out var slot) || !ReferenceEquals(slot.Live, connection))
                return;
            RecordDisconnect(slot, connection, reason);
            connection.DispatchEligible = false;
            slot.Live = null;
            dropped = true;
        }

        if (dropped)
            Notify(connection.RunnerId);
    }

    // Caller holds _gate.
    private void RecordDisconnect(RunnerSlot slot, PhoneHomeLiveConnection connection, string reason)
    {
        connection.TryRecordDisconnect(reason);
        // The current connection retires once, even if its endpoint closes after
        // supersession. A lease lapse on a recovered epoch isn't a failed reconnect.
        if (!ReferenceEquals(slot.LastRecovered, connection))
            slot.FailedRecoveries++;
        slot.LastDisconnect = new LastDisconnectRecord(
            connection.LastDisconnectReason ?? reason,
            connection.LastDisconnectAtUtc ?? _clock.GetUtcNow(),
            connection.Epoch);
    }

    /// <summary>CARD-0679 D-1: connections accepted since this process started.</summary>
    public long Reconnects
    {
        get
        {
            lock (_gate)
                return _slots.Values.Sum(slot => slot.Reconnects);
        }
    }

    public int? DeclaredCapacity(string runnerId)
    {
        var live = SnapshotLive(runnerId);
        if (live is null)
            return null;
        if (!live.DispatchEligible || !live.SocketOpen
            || live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
            return null;
        return live.Capacity;
    }

    public int MaxCapacity(string runnerId) =>
        _slots.TryGetValue(runnerId, out var slot) && slot.Entry.Enabled
            ? slot.Entry.MaxCapacity
            : throw new NotFoundException("SessionRunner", runnerId);

    private async Task RecordHeartbeatCapacityChangeAsync(
        string runnerId, int oldCapacity, int capacity, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentIncidents.Add(new Antiphon.Server.Domain.Entities.AgentIncident
        {
            Id = Guid.NewGuid(), Kind = AgentIncidentKind.RunnerCapacityChanged,
            Severity = AlertSeverity.Info, CreatedAt = _clock.GetUtcNow().UtcDateTime,
            Message = $"Runner '{runnerId}' capacity {oldCapacity} -> {capacity} " +
                "(reconciled from runner heartbeat after capacity push)",
        });
        await db.SaveChangesAsync(ct);
        // Heartbeat capacity is an incident only. The instructions sweep is the backstop.
    }

    public async Task<PhoneHomeSetCapacityResponse> SetDeclaredCapacityAsync(
        string runnerId, int capacity, string reason, CancellationToken ct)
    {
        if (!_slots.TryGetValue(runnerId, out var slot) || !slot.Entry.Enabled)
            throw new NotFoundException("SessionRunner", runnerId);
        if (capacity < 1 || capacity > slot.Entry.MaxCapacity)
            throw new ValidationException("capacity",
                $"Capacity must be between 1 and {slot.Entry.MaxCapacity}.", PhoneHomeProblemTypes.Capacity);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationException("reason", "A reason is required.");

        var live = SnapshotLive(runnerId);
        if (live is null || !live.DispatchEligible || !live.SocketOpen
            || live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
            throw new ConflictException("Phone-home runner is unavailable.", PhoneHomeProblemTypes.Unavailable);

        PhoneHomeFrame reply;
        try
        {
            reply = await live.RequestAsync(PhoneHomeOperation.SetCapacity,
                new PhoneHomeSetCapacityRequest(capacity, reason), ct);
        }
        catch (PhoneHomeTransportException ex)
        {
            throw new ConflictException(ex.Message, ex.Code);
        }
        if (reply.Kind == PhoneHomeFrameKind.Error)
            throw new ConflictException(reply.ErrorDetail ?? "Runner refused capacity change.",
                reply.ErrorCode ?? PhoneHomeProblemTypes.UnsupportedOperation);
        var answer = reply.Payload?.Deserialize<PhoneHomeSetCapacityResponse>(PhoneHomeFraming.Json);
        if (reply.Kind != PhoneHomeFrameKind.Result || answer is not { Persisted: true }
            || answer.Capacity != capacity)
            throw new ConflictException("Runner did not confirm persisted capacity.",
                PhoneHomeProblemTypes.Capacity);

        lock (_gate)
        {
            if (!ReferenceEquals(slot.Live, live) || !live.DispatchEligible || !live.SocketOpen)
                throw new ConflictException("Runner connection changed during capacity push.",
                    PhoneHomeProblemTypes.Unavailable);
            live.SetCapacity(capacity);
        }

        SignalInstructions($"runner-capacity {runnerId}");
        return answer;
    }

    private void SignalInstructions(string reason)
    {
        if (_scopes is null)
            return;
        try
        {
            using var scope = _scopes.CreateScope();
            OrchestratorInstructionsSignal.Fire(scope.ServiceProvider, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Orchestrator instructions signal failed ({Reason})", reason);
        }
    }

    /// <summary>
    /// CARD-0679 D-10: the recovered connection's cached inventory, less entries unconfirmed for
    /// longer than <see cref="PhoneHomeRunnerSettings.InventoryMaxAge"/>. A connection that is not
    /// dispatch-eligible (still recovering), whose lease expired or whose socket closed vouches for nothing.
    /// </summary>
    public IReadOnlyCollection<Guid> LiveRemoteSessionIds()
    {
        var set = new HashSet<Guid>();
        foreach (var slot in _slots.Values)
        {
            var live = SnapshotOf(slot);
            if (live is null || !live.DispatchEligible || !live.SocketOpen
                || live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
                continue;
            foreach (var id in live.KnownLiveSessions(_settings.InventoryMaxAge))
                set.Add(id);
        }

        return set;
    }

    /// <summary>
    /// CARD-0679 (review 87af1bf6): sessions neither confirmed live nor confirmed gone. On the
    /// current recovered connection, the entries past <see cref="PhoneHomeRunnerSettings.InventoryMaxAge"/>;
    /// when that connection is not vouching (recovering, lease-expired, closed or gone), every entry
    /// of the last recovered one, until a newer connection's catch-up List answers for them.
    /// Before any connection has answered in this process (review f87b49a7) there is no inventory
    /// at all, so it is every session the desktop's own record binds to the accepted runner and
    /// has not seen end (Starting, Running, Stopping).
    /// </summary>
    public IReadOnlyCollection<Guid> UnknownRemoteSessionIds()
    {
        var set = new HashSet<Guid>();
        foreach (var slot in _slots.Values)
        {
            foreach (var id in UnknownFor(slot))
                set.Add(id);
        }

        // Callers treat the snapshot as immutable. A mutable set would let a reader insert a session
        // the runner never reported.
        return set.ToFrozenSet();
    }

    private IReadOnlyCollection<Guid> UnknownFor(RunnerSlot slot)
    {
        PhoneHomeLiveConnection? last;
        lock (_gate)
            last = slot.LastRecovered;
        if (last is null)
        {
            if (!RemoteInventoryPending(slot.Id))
                return [];
            IReadOnlyCollection<Guid> pending;
            try { pending = _pendingInventory.Read(slot.Id); }
            catch
            {
                // A successful first List can overtake even a failed bootstrap read.
                lock (_gate)
                {
                    if (slot.LastRecovered is null) throw;
                    return slot.LastRecovered.KnownLiveSessions();
                }
            }
            lock (_gate)
            {
                // Include current authoritative membership: ListLiveOrUnknownSessions may have
                // read its live half before this load blocked. Tombstones remain authoritative.
                return slot.LastRecovered is { } recovered ? recovered.KnownLiveSessions() : pending;
            }
        }

        var live = SnapshotOf(slot);
        if (live is not null && ReferenceEquals(live, last) && live.DispatchEligible && live.SocketOpen
            && !live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
            return live.UnconfirmedSessions(_settings.InventoryMaxAge);
        return last.KnownLiveSessions();
    }

    public bool RemoteInventoryPending(string? runnerId)
    {
        // A runner this desktop does not accept can never answer, so its sessions are not held open.
        if (string.IsNullOrWhiteSpace(runnerId) || !_slots.TryGetValue(runnerId, out var slot) || !slot.Entry.Enabled)
            return false;
        lock (_gate)
            return slot.LastRecovered is null;
    }

    private IReadOnlyList<WorkspaceSlotTransition>? CurrentTransitions(PhoneHomeLiveConnection? live) =>
        live is { SocketOpen: true } && !live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds))
            && IsCurrent(live) ? live.WorkspaceSlotTransitions : null;

    public IReadOnlyList<(string RunnerId, Guid StoreId, WorkspaceSlotTransition Transition)> LiveWorkspaceSlotTransitions()
    {
        var rows = new List<(string, Guid, WorkspaceSlotTransition)>();
        foreach (var slot in _slots.Values)
        {
            var live = SnapshotOf(slot);
            if (live is not null && CurrentTransitions(live) is { } transitions)
                foreach (var transition in transitions)
                    rows.Add((live.RunnerId, live.RunnerStoreId, transition));
        }
        return rows;
    }

    public PhoneHomeRunnerStatusDto Status(string runnerId)
    {
        if (RunnerRequestIntent.IsDesktopAlias(runnerId))
        {
            return new PhoneHomeRunnerStatusDto(
                RunnerPlatformWire.DesktopId, null, null, null, false, false, null, null, null, "desktop");
        }

        if (!_slots.TryGetValue(runnerId, out var slot))
            throw new NotFoundException("SessionRunner", runnerId);
        var live = SnapshotOf(slot);
        var leaseExpired = live is not null && live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds));
        var available = live is not null && !leaseExpired && live.SocketOpen;
        LastDisconnectRecord? last;
        RunnerCodexCliVersionDto? cli;
        RunnerRepositoryMaintenanceStatus? maintenance;
        long reconnects;
        lock (_gate)
        {
            last = slot.LastDisconnect;
            reconnects = slot.Reconnects;
            cli = slot.CodexCli;
            maintenance = slot.RepositoryMaintenance;
        }

        // CARD-0679 D-1: name why the runner is not available instead of a constant: the live
        // connection's own recorded end, an expired lease, or the last connection's end.
        var disconnectReason = available
            ? null
            : live?.LastDisconnectReason
                ?? (leaseExpired ? "lease_expired" : null)
                ?? (live is not null && !live.SocketOpen ? "socket_closed" : null)
                ?? last?.Reason
                ?? "unavailable";
        var eligible = live is { DispatchEligible: true } && available;
        var state = DrainState(runnerId);
        var draining = state is { Draining: true };
        var retired = state?.RetiredAt is not null;
        var (sessions, queued) = CountBoundWork(runnerId);
        return new PhoneHomeRunnerStatusDto(
            runnerId,
            live?.RunnerStoreId ?? slot.StoreId,
            live?.ProcessBootId ?? slot.BootId,
            live?.Epoch,
            available,
            eligible,
            live?.LastHeartbeatUtc,
            // CARD-0604: registration carries the platform and the capabilities DTO, so the status
            // a deploy or a restart row reads is the runner's own report, not a null placeholder.
            Platform: live?.Platform ?? slot.RegisteredPlatform,
            BuildVersion: live?.Capabilities?.Version ?? slot.Capabilities?.Version,
            DisconnectReason: disconnectReason,
            PendingEvents: live?.PendingEvents,
            PendingEventBytes: live?.PendingEventBytes,
            LastDisconnectAtUtc: live?.LastDisconnectAtUtc ?? last?.AtUtc,
            Reconnects: reconnects,
            LastCatchUpMs: live?.LastCatchUpMs,
            AcceptingNewWork: eligible && !draining && !retired,
            Draining: draining,
            DrainedAt: state?.DrainedAt,
            DrainReason: state?.DrainReason,
            RedirectTo: state?.RedirectTo,
            RetireWhenIdle: state?.RetireWhenIdle ?? false,
            IdleObservedAt: state?.IdleObservedAt,
            RetiredAt: state?.RetiredAt,
            RetireReason: state?.RetireReason,
            Sessions: sessions,
            QueuedTasks: queued,
            RunnerSessions: live?.ListedNonExited,
            CodexCliVersion: cli?.CodexCliVersion,
            CodexCliVersionCheckedAtUtc: cli?.CodexCliVersionCheckedAtUtc,
            // Display policy belongs to the kind that reports the sample (docs/agent-kinds.md
            // "Codex boundary", group I).
            CodexCliVersionError: _kindIntegrations.For(AgentKind.Codex).CliVersionDisplayError(cli, _clock.GetUtcNow()),
            CodexCliVersionStale: _kindIntegrations.For(AgentKind.Codex).CliVersionDisplayStale(cli, _clock.GetUtcNow()),
            EventMode: live is null ? null : live.EventWindow is null ? "legacy" : "window-v1",
            RepositoryMaintenance: maintenance)
        {
            WorkspaceSlotTransitions = CurrentTransitions(live),
        };
    }

    /// <summary>Null when this process has no database. Otherwise every non-terminal bound session and every queued unlaunched task.</summary>
    private (int? Sessions, int? QueuedTasks) CountBoundWork(string runnerId)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<AppDbContext>();
            if (db is null)
                return (null, null);
            var sessions = db.AgentSessions.Count(s => s.RunnerId == runnerId
                && s.Status != SessionStatus.Stopped
                && s.Status != SessionStatus.Failed);
            var queued = db.AgentTasks.Count(t => t.RunnerId == runnerId
                && t.Status == AgentTaskStatus.Queued
                && t.AgentSessionId == null);
            return (sessions, queued);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null);
        }
    }

    public RunnerDescriptor ObservedDesktop
    {
        get
        {
            lock (_desktopGate)
            {
                var snapshot = _desktopSnapshot;
                var row = DesktopDescriptor(snapshot.LastGood, snapshot.ObservedAt);
                // Dispatch can use the ambiguous-failure grace. A page must still show the outage.
                return snapshot.ConsecutiveFailures == 0 && IsRecent(snapshot.ObservedAt)
                    ? row : row with { Available = false, DispatchEligible = false, Stale = true };
            }
        }
    }

    public DesktopSessionObservation ObservedSessions
    {
        get
        {
            lock (_desktopGate)
            {
                var listed = _desktopSnapshot.Inventory;
                return IsRecent(listed.ObservedAt) && _desktopSnapshot.ConsecutiveFailures == 0
                    ? listed : new(listed.ObservedAt, null);
            }
        }
    }

    private bool IsRecent(DateTimeOffset? at) =>
        at.HasValue && _clock.GetUtcNow() - at.Value < TimeSpan.FromSeconds(PageRefreshSeconds);

    public async Task PollDesktopSessionsAsync(CancellationToken ct)
    {
        if (_desktopRunnerOff || _desktopHostPoll is null || _desktopListBackoff.IsWaiting)
            return;

        var started = _clock.GetTimestamp();
        var observed = _clock.GetUtcNow();
        SessionRunnerSessionDto[]? sessions = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var reply = await _desktopHostPoll.ReadSessionsAsync(linked.Token);
            if (reply.Value is { } rows)
                sessions = rows.Select(new RunnerContractMapper().Map).ToArray();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Desktop session inventory poll failed");
        }

        _desktopListBackoff.Observe(sessions is null, started);
        lock (_desktopGate)
        {
            _desktopSnapshot.Inventory = new(sessions is null ? _desktopSnapshot.Inventory.ObservedAt : observed, sessions);
        }
    }

    public async Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId))
        {
            if (_desktopRunnerOff)
                return DesktopRunnerOff();
            RunnerCapabilitiesProbe probe;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), _clock);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                probe = await _local.ProbeCapabilitiesAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                probe = new RunnerCapabilitiesProbe(null, "deadline", false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var (reason, definite) = RunnerCapabilitiesFailure.Classify(ex);
                probe = new RunnerCapabilitiesProbe(null, reason, definite);
            }

            var (caps, observedAt) = FoldDesktopProbe(probe);
            return DesktopDescriptor(caps, observedAt);
        }

        if (!_slots.TryGetValue(runnerId, out var slot))
            return null;
        var live = SnapshotOf(slot);
        var observed = RunnerPlatformWire.Normalize(live?.Platform ?? slot.RegisteredPlatform);
        var eligible = live is { DispatchEligible: true, SocketOpen: true }
            && !live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds));
        var display = string.IsNullOrWhiteSpace(slot.Entry.DisplayName) ? slot.Id : slot.Entry.DisplayName;
        return new RunnerDescriptor(
            slot.Id, display, observed,
            observed is null ? null : slot.PlatformObservedAt ?? live?.LastHeartbeatUtc ?? _clock.GetUtcNow(),
            eligible, eligible, !eligible, eligible ? live?.Capacity : null, LatestCapabilities(slot, live))
        {
            WorkspaceSlotPool = eligible && live?.WorkspaceSlotPool is { } pool && IsCurrent(live) ? pool : null,
        };
    }

    public async Task<RunnerDescriptor?> DescribeForPollingAsync(string? runnerId, CancellationToken ct)
    {
        if (_desktopRunnerOff || _desktopHostPoll is null
            || !(string.IsNullOrWhiteSpace(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId)))
            return await DescribeAsync(runnerId, ct);
        if (_desktopCapabilityBackoff.IsWaiting)
        {
            lock (_desktopGate)
            {
                var age = _clock.GetUtcNow() - _desktopSnapshot.ObservedAt;
                var grace = TimeSpan.FromSeconds(_settings.DesktopCapabilitiesGraceSeconds);
                return !_desktopSnapshot.Absent && grace > TimeSpan.Zero && age <= grace
                    ? DesktopDescriptor(_desktopSnapshot.LastGood, _desktopSnapshot.ObservedAt)
                    : DesktopDescriptor(null, null);
            }
        }

        var started = _clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        RunnerHostPollResult<RunnerCapabilitiesDto> reply;
        try { reply = await _desktopHostPoll.ReadCapabilitiesAsync(linked.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            reply = new(RunnerHostPollStatus.TimedOut);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (JsonException or NotSupportedException))
        {
            var (reason, _) = RunnerCapabilitiesFailure.Classify(ex);
            _desktopCapabilityBackoff.Observe(false, started);
            var (faultedCaps, faultedAt) = FoldDesktopProbe(new(null, reason, true), exception: ex);
            return DesktopDescriptor(faultedCaps, faultedAt);
        }
        _desktopCapabilityBackoff.Observe(reply.Unavailable || reply.Status == RunnerHostPollStatus.Unsupported, started);
        var probe = reply.Status == RunnerHostPollStatus.Received
            ? RunnerCapabilitiesProbe.From(reply.Value)
            : new RunnerCapabilitiesProbe(null, reply.Status.ToString(), reply.Status != RunnerHostPollStatus.TimedOut);
        var (caps, at) = FoldDesktopProbe(probe, logProbe: false);
        return DesktopDescriptor(caps, at);
    }

    /// <summary>GitHub #184: the desktop row with no session runner: absent, with one log line for the process.</summary>
    private RunnerDescriptor DesktopRunnerOff()
    {
        if (Interlocked.Exchange(ref _desktopRunnerOffLogged, 1) == 0)
            _logger.LogInformation("Desktop runner capabilities probe off: no session runner (ReviewOnly:Enabled)");
        return DesktopDescriptor(null, null);
    }

    private static RunnerDescriptor DesktopDescriptor(RunnerCapabilitiesDto? caps, DateTimeOffset? observedAt)
    {
        var platform = RunnerPlatformWire.Normalize(caps?.Platform);
        var features = caps?.Features ?? [];
        return new(RunnerPlatformWire.DesktopId, "Desktop", platform,
            platform is null ? null : observedAt,
            caps is not null, caps is not null && features.Contains(RunnerPlatformWire.Feature),
            platform is null, null, caps);
    }

    /// <summary>
    /// CARD-1424 D-1..D-5: folds one desktop probe into the last-known-good snapshot. A success
    /// replaces it (observed now). An ambiguous failure serves it while it is at most
    /// <c>DesktopCapabilitiesGraceSeconds</c> old; a definite failure marks the runner absent until
    /// the next success. Null capabilities mean the row is stale.
    /// </summary>
    private (RunnerCapabilitiesDto? Capabilities, DateTimeOffset? ObservedAt) FoldDesktopProbe(
        RunnerCapabilitiesProbe probe, bool logProbe = true, Exception? exception = null)
    {
        var now = _clock.GetUtcNow();
        Action? log = null;
        RunnerCapabilitiesDto? served;
        DateTimeOffset? observedAt;
        lock (_desktopGate)
        {
            var snapshot = _desktopSnapshot;
            if (probe.Capabilities is { } fresh)
            {
                if (logProbe && snapshot.ConsecutiveFailures > 0)
                {
                    var failures = snapshot.ConsecutiveFailures;
                    var seconds = (long)(now - snapshot.StreakStartedAt).TotalSeconds;
                    log = () => _logger.LogInformation(
                        "Desktop runner capabilities recovered after {Failures} failed probes in {Seconds}s", failures, seconds);
                }

                snapshot.LastGood = fresh;
                snapshot.ObservedAt = now;
                snapshot.Absent = false;
                snapshot.ConsecutiveFailures = 0;
                snapshot.LastReason = null;
                snapshot.LastServing = null;
                served = fresh;
                observedAt = now;
            }
            else
            {
                var reason = probe.FailureReason ?? RunnerCapabilitiesProbe.NoAnswer;
                if (probe.Definite)
                    snapshot.Absent = true;
                double? age = snapshot.LastGood is null ? null : (now - snapshot.ObservedAt).TotalSeconds;
                var serving = !snapshot.Absent && _settings.DesktopCapabilitiesGraceSeconds > 0
                    && age is { } a && a <= _settings.DesktopCapabilitiesGraceSeconds;
                if (snapshot.ConsecutiveFailures++ == 0)
                    snapshot.StreakStartedAt = now;
                var write = snapshot.ConsecutiveFailures == 1
                    || !string.Equals(reason, snapshot.LastReason, StringComparison.Ordinal)
                    || (!serving && snapshot.LastServing != false)
                    || (now - snapshot.LastLoggedAt).TotalSeconds >= _settings.DesktopCapabilitiesFailureLogSeconds;
                snapshot.LastReason = reason;
                snapshot.LastServing = serving;
                if (logProbe && write)
                {
                    snapshot.LastLoggedAt = now;
                    var failures = snapshot.ConsecutiveFailures;
                    var ageSeconds = age is { } seen ? (long?)seen : null;
                    var state = serving ? "last-good" : "stale";
                    log = () => _logger.LogWarning(exception,
                        "Desktop runner capabilities probe failed reason {Reason} consecutive {Failures} snapshotAgeSeconds {AgeSeconds} serving {Serving}",
                        reason, failures, ageSeconds, state);
                }

                served = serving ? snapshot.LastGood : null;
                observedAt = serving ? snapshot.ObservedAt : null;
            }
        }

        log?.Invoke();
        return (served, observedAt);
    }

    private bool IsCurrent(PhoneHomeLiveConnection connection)
    {
        lock (_gate)
            return _slots.TryGetValue(connection.RunnerId, out var slot)
                && ReferenceEquals(slot.Live, connection) && slot.Epoch == connection.Epoch
                && slot.StoreId == connection.RunnerStoreId && slot.BootId == connection.ProcessBootId;
    }

    private void ObserveCodexCli(PhoneHomeLiveConnection connection, RunnerCodexCliVersionDto sample)
    {
        lock (_gate)
        {
            if (!IsCurrent(connection)) return;
            var slot = _slots[connection.RunnerId];
            if (sample.CodexCliVersionCheckedAtUtc is not { } completed) return;
            if (slot.CodexCli?.CodexCliVersionCheckedAtUtc is { } previous && completed < previous) return;
            slot.CodexCli = sample;
        }
    }

    internal void ObserveHeartbeatHostStats(PhoneHomeLiveConnection connection, RunnerHostStatsDto sample)
    {
        if (sample.At is null || sample.Current is null)
            return;
        var cache = _hostStats;
        if (cache is null)
            return;
        TryApplyHostPollResult(connection.RunnerId, connection.Epoch,
            () => cache.Record(connection.RunnerId, sample));
    }

    private void ObserveRepositoryMaintenance(PhoneHomeLiveConnection connection, RunnerRepositoryMaintenanceStatus sample)
    {
        lock (_gate)
        {
            if (!IsCurrent(connection)) return;
            _slots[connection.RunnerId].RepositoryMaintenance = sample;
        }
    }

    private RunnerCapabilitiesDto? LatestCapabilities(RunnerSlot slot, PhoneHomeLiveConnection? live)
    {
        lock (_gate)
        {
            var caps = live?.Capabilities ?? slot.Capabilities;
            return caps is null ? null : caps with
            {
                Herdr = live?.Herdr,
                CodexCliVersion = slot.CodexCli?.CodexCliVersion,
                CodexCliVersionCheckedAtUtc = slot.CodexCli?.CodexCliVersionCheckedAtUtc,
                CodexCliVersionError = slot.CodexCli?.CodexCliVersionError,
                CodexCliLauncherFingerprint = slot.CodexCli?.CodexCliLauncherFingerprint,
            };
        }
    }

    /// <summary>The live connection for <paramref name="runnerId"/> only. Never another runner's socket.</summary>
    public int? KnownLiveSessionCount(string runnerId) =>
        SnapshotLive(runnerId)?.KnownLiveSessions().Count;

    public IPhoneHomeRunnerClient? TryGetLiveClient(string runnerId) =>
        SnapshotLive(runnerId) is { SocketOpen: true } live ? new PhoneHomeRunnerClient(live) : null;

    IReadOnlyList<string> IPhoneHomeRecoveryDirectory.RemoteRunnerIds => RemoteRunnerIds;

    TimeSpan IPhoneHomeRecoveryDirectory.DefaultInventoryRequestTimeout =>
        PhoneHomeLiveConnection.RequestTimeoutFor(PhoneHomeOperation.List);

    IPhoneHomeRecoveryConnection? IPhoneHomeRecoveryDirectory.SnapshotRecoveryConnection(string runnerId) =>
        SnapshotLive(runnerId);

    string? IPhoneHomeRecoveryDirectory.LeaseRecoveryRefusal(IPhoneHomeRecoveryConnection connection) =>
        LeaseRecoveryRefusal((PhoneHomeLiveConnection)connection);

    bool IPhoneHomeRecoveryDirectory.TryRecoverLease(IPhoneHomeRecoveryConnection connection, out string? refusal) =>
        TryRecoverLease((PhoneHomeLiveConnection)connection, out refusal);

    void IPhoneHomeRecoveryDirectory.MarkRecovered(IPhoneHomeRecoveryConnection connection) =>
        MarkRecovered((PhoneHomeLiveConnection)connection);

    public PhoneHomeLiveConnection? SnapshotLive(string? runnerId)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId))
            return null;
        return _slots.TryGetValue(runnerId, out var slot) ? SnapshotOf(slot) : null;
    }

    /// <summary>The single configured remote, for callers that predate a runner id. Null when several are configured.</summary>
    public PhoneHomeLiveConnection? SnapshotLive()
    {
        if (_slots.Count != 1)
            return null;
        return SnapshotOf(_slots.Values.First());
    }

    private PhoneHomeLiveConnection? SnapshotOf(RunnerSlot slot)
    {
        PhoneHomeLiveConnection? expired;
        PhoneHomeLiveConnection? live;
        lock (_gate)
            live = ReadSnapshot(slot, out expired);
        if (expired is not null)
            ReportLeaseExpired(slot.Id, expired);
        return live;
    }

    // Caller holds _gate. A lease that flips eligible to ineligible is reported after the lock.
    private PhoneHomeLiveConnection? ReadSnapshot(RunnerSlot slot, out PhoneHomeLiveConnection? expired)
    {
        expired = null;
        if (slot.Live is null)
            return null;
        if (slot.Live.IsLeaseExpired(TimeSpan.FromSeconds(_settings.LeaseSeconds)))
        {
            if (slot.Live.DispatchEligible)
                expired = slot.Live;
            slot.Live.DispatchEligible = false;
        }

        return slot.Live;
    }

    /// <summary>CARD-1964 L1: once per eligible-to-ineligible lease flip, after the lock.</summary>
    private void ReportLeaseExpired(string runnerId, PhoneHomeLiveConnection expired)
    {
        _logger.LogWarning(
            "Phone-home runner {RunnerId} epoch {Epoch} lease expired: no heartbeat for {SinceHeartbeatSeconds}s "
            + "(lease {LeaseSeconds}s, socket {SocketState}, pendingEvents {PendingEvents}); dispatch-ineligible "
            + "until lease re-recovery",
            runnerId, expired.Epoch, (long)(expired.Clock.GetUtcNow() - expired.LastHeartbeatUtc).TotalSeconds,
            _settings.LeaseSeconds, expired.SocketState, expired.PendingEvents);
        Notify(runnerId);
    }

    /// <summary>CARD-1424 D-1: the desktop's last good capabilities and the current failure streak. Guarded by <c>_desktopGate</c>.</summary>
    private sealed class DesktopCapabilitiesSnapshot
    {
        public DesktopSessionObservation Inventory = new(null, null);
        public RunnerCapabilitiesDto? LastGood;
        public DateTimeOffset ObservedAt;
        public bool Absent;
        public int ConsecutiveFailures;
        public string? LastReason;
        public bool? LastServing;
        public DateTimeOffset StreakStartedAt;
        public DateTimeOffset LastLoggedAt;
    }

    private sealed class RunnerSlot
    {
        public required string Id;
        public required PhoneHomeRunnerEntry Entry;
        public PhoneHomeLiveConnection? Live;
        public PhoneHomeLiveConnection? LastRecovered;
        public Guid? StoreId;
        public Guid? BootId;
        public bool StoreReplacementAuthorized;
        public DateTimeOffset LeaseUntil;
        public long Epoch;
        public long Reconnects;
        public int FailedRecoveries;
        public LastDisconnectRecord? LastDisconnect;
        public string? RegisteredPlatform;
        public DateTimeOffset? PlatformObservedAt;
        public RunnerCapabilitiesDto? Capabilities;
        public RunnerCodexCliVersionDto? CodexCli;
        public RunnerRepositoryMaintenanceStatus? RepositoryMaintenance;
        public int RegisteredCapacity;
        public RunnerState? State;
    }

    /// <summary>
    /// CARD-0727 D-6. Stores the mirrored row. The red-commit body does not gate
    /// <see cref="Resolve"/>; <see cref="ResolveForNewWork"/> grows the refusal.
    /// </summary>
    public void ApplyState(string runnerId, RunnerState state)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || !_slots.TryGetValue(runnerId, out var slot))
            throw new NotFoundException("SessionRunner", runnerId);
        lock (_gate)
        {
            if (slot.State?.RetiredAt is not null && state.RetiredAt is null && !state.Draining)
                slot.StoreReplacementAuthorized = true;
            else if (state.RetiredAt is not null)
                slot.StoreReplacementAuthorized = false;
            slot.State = state;
        }
    }

    public RunnerState? DrainState(string? runnerId)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || !_slots.TryGetValue(runnerId, out var slot))
            return null;
        lock (_gate)
            return slot.State;
    }

    private sealed record LastDisconnectRecord(string Reason, DateTimeOffset AtUtc, long Epoch);

    private sealed record Ticket(
        string Value,
        string RunnerId,
        Guid RunnerStoreId,
        Guid ProcessBootId,
        DateTimeOffset ExpiresAtUtc,
        int Capacity,
        string? Platform,
        RunnerCapabilitiesDto? Capabilities,
        long Epoch, PhoneHomeLimits Limits, PhoneHomeEventWindowOptions? EventWindow);
}
