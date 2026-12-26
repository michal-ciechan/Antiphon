using Antiphon.TestSupport;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Orchestration;

namespace Antiphon.E2E.Fixtures;

internal sealed record LandDeliveryOptions(
    string Root, string Cut = "none", string CompletionForm = "raw", bool UseShortInterruptedAttemptGuard = false,
    LandDeliveryOptions.RecoveryClock? QueueClock = null)
{
    internal sealed class RecoveryClock(DateTime at) : TimeProvider
    {
        private long _heldTicks = at.Ticks;

        public override DateTimeOffset GetUtcNow()
        {
            var ticks = Interlocked.Read(ref _heldTicks);
            return ticks == 0 ? TimeProvider.System.GetUtcNow() : new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        public void Resume() => Interlocked.Exchange(ref _heldTicks, 0);
    }

    public string Gate => Path.Combine(Root, "caller-busy");
    public void Configure(Dictionary<string, string?> settings)
    {
        settings["Agents:DefaultDefinition"] = "c467-grok";
        // This definition always runs the staged native FakeGrok, which has no credential store.
        settings["Agents:GrokCredentialProbeEnabled"] = "false";
        settings["Agents:Definitions:c467-grok:Kind"] = "Grok";
        settings["Agents:Definitions:c467-grok:Exe"] = TestHelperOutput.PathOf("Antiphon.FakeGrok", "fakegrok.exe");
        settings["Agents:Definitions:c467-grok:Env:GROK_HOME"] = Path.Combine(Root, "native");
        settings["Agents:Definitions:c467-grok:Env:ANTIPHON_FAKE_BUSY_GATE"] = Gate;
        settings["Agents:Definitions:c467-grok:Env:ANTIPHON_FAKE_REPORT_HOLD"] = Path.Combine(Root, "review-report-hold");
        settings["Agents:Definitions:c467-grok:Env:ANTIPHON_FAKE_ASSISTANT_FILE"] = Path.Combine(Root, "review-assistant.txt");
        settings["Agents:Definitions:c467-grok:NonSecretEnvironmentNames:0"] = "GROK_HOME";
        settings["Agents:Definitions:c467-grok:NonSecretEnvironmentNames:1"] = "ANTIPHON_FAKE_BUSY_GATE";
        settings["Agents:Definitions:c467-grok:NonSecretEnvironmentNames:2"] = "ANTIPHON_FAKE_REPORT_HOLD";
        settings["Agents:Definitions:c467-grok:NonSecretEnvironmentNames:3"] = "ANTIPHON_FAKE_ASSISTANT_FILE";
        if (string.Equals(CompletionForm, "Apply", StringComparison.Ordinal))
        {
            settings["Delegation:OutputDistillerMode"] = "Apply";
            settings["Delegation:OutputDistillerWaitSeconds"] = "2";
        }
        settings["Git:WorkspacePath"] = Path.Combine(Root, "repo");
        settings["Git:WorktreeBasePath"] = Path.Combine(Root, "trees");
        settings["GitHub:Enabled"] = "false";
        // Delivery/dispatch use hosted services, not Hangfire's machine-wide maintenance jobs.
        settings["Hangfire:ServerEnabled"] = "false";
        settings["ChannelBridge:Enabled"] = "false";
        settings["AntiphonMessaging:BootstrapServers"] = "127.0.0.1:1";
        settings["Delegation:CheckInterpreterEnabled"] = "false";
        settings["Delegation:DiagnoseEnabled"] = "false";
        settings["Delegation:OutputDistillerEnabled"] = string.Equals(CompletionForm, "Apply", StringComparison.Ordinal) ? "true" : "false";
        settings["Delegation:MaxTasksPerRoot"] = "1"; // Preserve the real conflict cap branch; never launch a model helper.
        settings["Supervision:DeliveryVerification:Enabled"] = "true";
        settings["Supervision:DeliveryVerification:TranscriptConfirmEnabled"] = "true";
        if (UseShortInterruptedAttemptGuard)
        {
            // Keep all three components of the guard for the owned pre-typing crash witness.
            settings["Supervision:DeliveryVerification:TranscriptConfirmTimeoutSeconds"] = "10";
            settings["Supervision:DeliveryVerification:PostFailureConfirmGraceSeconds"] = "3";
            settings["Supervision:DeliveryVerification:UnobservableBaselineConfirmClockToleranceSeconds"] = "2";
        }
        // Exercise the hosted stranded-queue sweep without waiting a minute for its first pass.
        // The sweep still uses the production age and delivery-verification guards.
        settings["Supervision:RcWatch:ProbeIntervalSeconds"] = "10";
    }
    public void ConfigureServices(IServiceCollection services)
    {
        if (QueueClock is { } queueClock)
        {
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton(p => ActivatorUtilities.CreateInstance<SessionMessageQueueService>(p, queueClock));
        }
        // The CLI probes the real version endpoint before sending a land request. Give this
        // fixture's unstamped server a checkout identity while preserving its advertised capabilities.
        services.ConfigureHttpJsonOptions(options =>
        {
            var json = options.SerializerOptions;
            var resolver = json.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
            json.TypeInfoResolver = resolver.WithAddedModifier(type =>
            {
                if (type.Type != typeof(AntiphonVersionDto) || AntiphonVersion.Sha != "unknown")
                    return;

                using var checkout = new LibGit2Sharp.Repository(AntiphonAppFixture.FindRepositoryRoot());
                var sha = checkout.Head.Tip?.Sha ?? throw new InvalidOperationException("The land fixture checkout has no HEAD commit.");
                var versionProperty = type.Properties.Single(property =>
                    property.AttributeProvider is PropertyInfo { Name: nameof(AntiphonVersionDto.Version) });
                versionProperty.Get = _ => sha;
            });
        });

        // Allowed roots are also scanned as repositories. The evidence parent is not a Git
        // root: Git would walk upward from it into the checkout running this fixture.
        services.PostConfigure<DelegationSettings>(settings => settings.AllowedRoots =
            [Path.Combine(Root, "repo"), Path.Combine(Root, "trees", "source")]);
        services.AddSingleton<LandDeliveryBoundary>(p => new FileBoundary(this, p.GetRequiredService<IServiceScopeFactory>()));
        var lease = services.SingleOrDefault(d => d.ServiceType == typeof(IRepositoryMutationLease));
        if (lease is not null) services.Remove(lease);
        services.AddSingleton<IRepositoryMutationLease>(p =>
        {
            var git = p.GetRequiredService<ILandingGit>();
            IRepositoryMutationLease inner = new RepositoryMutationLease(git);
            inner = new MoveDefaultOnLease(inner, Root, p.GetRequiredService<IServiceScopeFactory>());
            return new DeleteDefaultOnLease(inner, Root, git);
        });
        var clock = new LandClock(Root);
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.TryAddScoped<IAgentTaskLandStore, AgentTaskLandStore>();
        services.AddScoped(p => ActivatorUtilities.CreateInstance<AgentTaskLandService>(p, clock));
        services.AddScoped(p => ActivatorUtilities.CreateInstance<AgentTaskLandingProtocol>(p, clock));
        services.TryAddScoped<IAgentTaskLandingProtocolStore, AgentTaskLandingProtocolStore>();
        services.TryAddScoped<ILandingProtocolAdmissionReader, LandingProtocolAdmissionReader>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.AddScoped(p => ActivatorUtilities.CreateInstance<AgentTaskLandMonitorService>(p, clock));
        services.TryAddScoped<ILandNotificationStore, LandNotificationStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped(p => ActivatorUtilities.CreateInstance<AgentTaskLandNotificationService>(p, clock));
        services.AddScoped(p => ActivatorUtilities.CreateInstance<AttentionService>(p, clock));
        // CARD-1759 pages due notices on the scan scope's TimeProvider, and the monitor stamps
        // NextAttemptAt with this clock. Replace in place so hosted start order is unchanged.
        var scan = services.SingleOrDefault(d => d.ServiceType == typeof(IHostedService)
            && d.ImplementationType == typeof(AgentTaskLandNotificationHostedService));
        if (scan is not null)
            services[services.IndexOf(scan)] = ServiceDescriptor.Singleton<IHostedService>(p => new AgentTaskLandNotificationHostedService(
                new LandClockScopes(p.GetRequiredService<IServiceScopeFactory>(), clock),
                p.GetRequiredService<ILogger<AgentTaskLandNotificationHostedService>>()));
        services.AddSingleton<ILandingGit>(new EvidenceGit(Root));
        // The real verifier (build slot + dotnet build), recorded as receipt-wait progress.
        var verifier = services.Last(d => d.ServiceType == typeof(ILandingVerifier));
        services.Remove(verifier);
        services.AddSingleton<ILandingVerifier>(p => new LandVerifierEvidence(Root, verifier.ImplementationFactory is { } make
            ? (ILandingVerifier)make(p)
            : verifier.ImplementationInstance as ILandingVerifier
                ?? (ILandingVerifier)ActivatorUtilities.CreateInstance(p, verifier.ImplementationType!)));
        services.AddTransient<IStartupFilter>(_ => new AcceptanceObserver(Root));
        services.AddSingleton(p => new PtyDeliveryProfile(p.GetRequiredService<IServiceScopeFactory>(),
            p.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PtyDeliveryProfile>>(),
            p.GetRequiredService<IOptions<DelegationSettings>>(), p.GetRequiredService<TimeProvider>(), backendOverride: "modern"));
        services.AddSingleton<Antiphon.Messaging.Client.IAntiphonMessagingProducer, RefusingCanaryMessaging>();
        services.AddSingleton<Antiphon.Messaging.Client.IAntiphonMessagingConsumer, RefusingCanaryMessaging>();
    }

    /// <summary>
    /// Fires once when <c>move-default-on-lease.json</c> is present: after the dispatcher's
    /// pre-lease base observation and before the locked claim, matching
    /// AgentTaskDispatchBaseGuardTests.C508_GuardRefMismatchWarnedOnce.
    /// </summary>
    private sealed class MoveDefaultOnLease(IRepositoryMutationLease inner, string root, IServiceScopeFactory scopes)
        : IRepositoryMutationLease
    {
        private int _fired;

        public async Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct)
        {
            var path = Path.Combine(root, "move-default-on-lease.json");
            if (File.Exists(path) && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
                var projectId = doc.RootElement.GetProperty("projectId").GetGuid();
                var baseBranch = doc.RootElement.GetProperty("baseBranch").GetString()!;
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Projects.Where(p => p.Id == projectId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.BaseBranch, baseBranch), ct);
                await File.WriteAllTextAsync(Path.Combine(root, "move-default-on-lease.fired.json"),
                    JsonSerializer.Serialize(new { projectId, baseBranch, at = DateTime.UtcNow, pid = Environment.ProcessId }), ct);
            }
            return await inner.TryAcquireAsync(repository, owner, ct);
        }

        public bool Owns(RepositoryLease lease, string commonDirectory) =>
            inner.Owns(lease, commonDirectory);

        public Task<string?> DescribeUnavailableAsync(string repository, CancellationToken ct) =>
            inner.DescribeUnavailableAsync(repository, ct);
    }

    /// <summary>
    /// Fires once when <c>delete-default-on-lease.json</c> is present: after the pre-lease
    /// observation and before the locked claim, <c>git branch -D</c> removes the named branch
    /// so a vanished default still owes the stale-observation and unresolved-default warnings.
    /// </summary>
    private sealed class DeleteDefaultOnLease(IRepositoryMutationLease inner, string root, ILandingGit git)
        : IRepositoryMutationLease
    {
        private int _fired;

        public async Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct)
        {
            var path = Path.Combine(root, "delete-default-on-lease.json");
            if (File.Exists(path) && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
                var branch = doc.RootElement.GetProperty("branch").GetString()!;
                var start = new ProcessStartInfo("git")
                {
                    WorkingDirectory = repository,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var arg in new[] { "-c", "gc.auto=0", "branch", "-D", branch })
                    start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(ct);
                var error = await stderr;
                _ = await stdout;
                if (git is EvidenceGit evidence) evidence.DropCachedReads();
                await File.WriteAllTextAsync(Path.Combine(root, "delete-default-on-lease.fired.json"),
                    JsonSerializer.Serialize(new { branch, repository, exit = process.ExitCode, error, at = DateTime.UtcNow, pid = Environment.ProcessId }), ct);
                if (process.ExitCode != 0)
                    throw new IOException($"git branch -D {branch} in {repository} exited {process.ExitCode}: {error}");
            }
            return await inner.TryAcquireAsync(repository, owner, ct);
        }

        public bool Owns(RepositoryLease lease, string commonDirectory) =>
            inner.Owns(lease, commonDirectory);

        public Task<string?> DescribeUnavailableAsync(string repository, CancellationToken ct) =>
            inner.DescribeUnavailableAsync(repository, ct);
    }

    private sealed class FileBoundary(LandDeliveryOptions options, IServiceScopeFactory scopes) : LandDeliveryBoundary
    {
        private int _enqueueCalls;
        public override bool DropWakeup(string boundary, Guid identity)
        {
            var drop = options.Cut == "lost-flush" && boundary == "completion"
                || options.Cut == "idle-lost-wakeup" && boundary == "completion"
                || options.Cut == "lost-request" && boundary == "land-request"
                // rc b8cbfb24 e2e-all-split-8: this child is killed while held at
                // queue-committed-before-wakeup, so it must not wake the caller at all. The queue
                // insert schedules its own completion flush (CARD-1360) and the 5 s scan wakes a
                // linked unattempted row; either could claim the row and type it before the kill,
                // leaving the CARD-1892 unknown attempt a Grok caller holds instead of the crash
                // this cut models. The restarted child recovers through its own sweep and scan.
                || options.Cut == "review-before-wakeup" && boundary is "completion" or "completion-schedule";
            // CARD-1305: record each dropped wakeup so a test can witness that its cut fired for the
            // identity it later sees delivered through the remaining recovery sources.
            if (drop)
                File.WriteAllText(Path.Combine(options.Root, $"wakeup-dropped-{boundary}-{Guid.NewGuid():N}.observation.json"),
                    JsonSerializer.Serialize(new { boundary, identity, cut = options.Cut, at = DateTime.UtcNow, pid = Environment.ProcessId }));
            return drop;
        }
        public override async Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary is "completion-scan" or "notification-scan" or "queue-existing-key" or "dispatch-warning-intent-scan")
                await File.WriteAllTextAsync(Path.Combine(options.Root, $"{boundary}-{Guid.NewGuid():N}.observation.json"),
                    JsonSerializer.Serialize(new { boundary, taskId, identity, at = DateTime.UtcNow, pid = Environment.ProcessId }), ct);
            var dispatchFile = Path.Combine(options.Root, "dispatch-task.txt");
            if (File.Exists(dispatchFile))
            {
                var owned = Guid.Parse(await File.ReadAllTextAsync(dispatchFile, ct));
                if (boundary == "dispatch-warning-before-materialize")
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    taskId = await db.AgentTaskDispatchWarningIntents.Where(i => i.Id == identity).Select(i => i.TaskId).SingleAsync(ct);
                }
                if (taskId != owned) return;
            }
            // CARD-1359: opt-in slow-launch seam. slow-launch.json maps a boundary name to seconds; the
            // owned task's reach of that boundary is recorded and then held that long, so a test can
            // stretch the dispatch path between the claim commit and a later barrier while real
            // dispatch-side markers keep moving. An absent or non-matching file changes nothing.
            var slowLaunch = Path.Combine(options.Root, "slow-launch.json");
            if (File.Exists(slowLaunch))
            {
                var delays = JsonSerializer.Deserialize<Dictionary<string, int>>(await File.ReadAllTextAsync(slowLaunch, ct)) ?? new();
                if (delays.TryGetValue(boundary, out var seconds) && seconds > 0)
                {
                    var observation = Path.Combine(options.Root, $"slow-launch-{boundary}-{Guid.NewGuid():N}.observation.json");
                    var observationDraft = observation + ".tmp";
                    await File.WriteAllTextAsync(observationDraft,
                        JsonSerializer.Serialize(new { boundary, taskId, identity, seconds, at = DateTime.UtcNow, pid = Environment.ProcessId }), ct);
                    File.Move(observationDraft, observation);
                    await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
                }
            }
            if (options.Cut == "enqueue-errors" && boundary == "before-enqueue")
            {
                // enqueue-errors-task.txt keeps the throws on that task. Absent, the first two
                // before-enqueue reaches in the process still throw (C467_V31).
                var namedPath = Path.Combine(options.Root, "enqueue-errors-task.txt");
                var counts = !File.Exists(namedPath);
                if (!counts)
                {
                    var text = (await File.ReadAllTextAsync(namedPath, ct)).Trim();
                    counts = Guid.TryParse(text, out var named) && named == taskId;
                }
                if (counts && await InjectEnqueueFailureAsync(namedPath, identity, ct))
                {
                    await File.WriteAllTextAsync(Path.Combine(options.Root, $"enqueue-failure-{Guid.NewGuid():N}.json"),
                        JsonSerializer.Serialize(new { taskId, identity }), ct);
                    throw new IOException("Owned notification insert failure");
                }
            }
            var blocked = boundary == "before-execution" && !File.Exists(Path.Combine(options.Root, "execute.release"))
                || options.Cut == "terminal" && boundary is "terminal-committed" or "before-enqueue"
                || options.Cut == "queue" && boundary == "queue-inserted"
                || options.Cut == "receipt" && boundary == "receipt-before-save"
                || options.Cut == "attempt" && boundary == "queue-before-typing"
                // Transcript confirmation is independent of the queue verdict save. Hold both
                // saves so the crash cut observes the prompt before either verdict is committed.
                || options.Cut == "verdict" && boundary is "queue-before-verdict" or "receipt-before-save";
            blocked |= options.Cut == "dispatch-claim" && boundary is "dispatch-warning-claim-committed" or "dispatch-warning-before-materialize"
                || options.Cut == "dispatch-projection" && boundary == "dispatch-warning-before-commit"
                || options.Cut == "pre-enqueue" && boundary == "before-enqueue"
                || options.Cut == "review-before-save" && boundary == "settlement-before-save"
                || options.Cut == "review-before-commit" && boundary == "settlement-before-commit"
                || options.Cut == "review-committed" && boundary == "settlement-saved"
                || options.Cut == "review-queue-before-commit" && boundary == "queue-before-commit"
                || options.Cut == "review-queue-inserted" && boundary == "queue-inserted"
                || options.Cut == "review-before-wakeup" && boundary == "queue-committed-before-wakeup";
            if (!blocked || File.Exists(Path.Combine(options.Root, boundary + ".release"))) return;
            Antiphon.Tests.TestHelpers.TestTrace.FlushLocal();
            var barrierPath = Path.Combine(options.Root, boundary + ".barrier.json");
            var temporary = barrierPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
            { boundary, taskId, identity, nonce = Path.GetFileName(options.Root), pid = Environment.ProcessId, start = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime() }), ct);
            File.Move(temporary, barrierPath, true);
            while (!File.Exists(Path.Combine(options.Root, boundary + ".release"))
                && !(boundary == "before-execution" && File.Exists(Path.Combine(options.Root, "execute.release"))))
                await Task.Delay(50, ct);
        }

        // A named task throws until that note has two persisted attempts. Settlement and the 5 s
        // scan can both pass the due check and throw before either save lands; the loser's save
        // hits the concurrency token, so a process counter of two leaves the row at one attempt
        // and the next reach commits the queue id together with attempt 2.
        private async Task<bool> InjectEnqueueFailureAsync(string namedPath, Guid noteId, CancellationToken ct)
        {
            if (!File.Exists(namedPath))
                return Interlocked.Increment(ref _enqueueCalls) <= 2;
            var persisted = await ReadNamedEnqueueAttemptsAsync(noteId, ct);
            return persisted is int attempts ? attempts < 2 : Interlocked.Increment(ref _enqueueCalls) <= 2;
        }

        private async Task<int?> ReadNamedEnqueueAttemptsAsync(Guid noteId, CancellationToken ct)
        {
            var overlay = Path.Combine(options.Root, "enqueue-errors-attempts-" + noteId.ToString("N") + ".txt");
            if (File.Exists(overlay))
            {
                var text = (await File.ReadAllTextAsync(overlay, ct)).Trim();
                return int.TryParse(text, out var attempts) ? attempts : null;
            }
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetService<AppDbContext>();
            if (db is null) return null;
            return await db.AgentTaskLandNotifications.AsNoTracking()
                .Where(n => n.Id == noteId)
                .Select(n => (int?)n.EnqueueAttempts)
                .SingleOrDefaultAsync(ct);
        }
    }

    /// <summary>Scopes for the hosted land-notification scan: the land clock, everything else unchanged.</summary>
    private sealed class LandClockScopes(IServiceScopeFactory inner, TimeProvider clock) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), clock);

        private sealed class Scope(IServiceScope scope, TimeProvider clock) : IServiceScope, IServiceProvider, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType)
                => serviceType == typeof(TimeProvider) ? clock : scope.ServiceProvider.GetService(serviceType);
            public void Dispose() => scope.Dispose();
            public ValueTask DisposeAsync() => scope is IAsyncDisposable owned ? owned.DisposeAsync() : DisposeSync();
            private ValueTask DisposeSync() { scope.Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class LandClock(string root) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var path = Path.Combine(root, "land-clock-seconds.txt");
            return DateTimeOffset.UtcNow.AddSeconds(File.Exists(path) && double.TryParse(File.ReadAllText(path), out var seconds) ? seconds : 0);
        }
    }

    /// <summary>
    /// CARD-0550/CARD-0459: native land issues ~740 git process spawns; at 80–200 ms each that
    /// consumes the 60 s receipt window before FakeGrok is even typed. Cache stable identity
    /// reads and collapse Inspect's paired IdentityAsync. Fetch of observation pins does not
    /// invalidate worktree identity. Production <see cref="LandingGit"/> stays uncached.
    /// </summary>
    private sealed class EvidenceGit(string root) : LandingGit
    {
        public void DropCachedReads()
        {
            lock (_gate) { _volatile.Clear(); _sourceObs.Clear(); }
        }

        private readonly object _gate = new();
        private readonly Dictionary<string, LandingGitResult> _stable = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LandingGitResult> _volatile = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LandingSourceObservation> _sourceObs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LandingRemoteObservation> _remoteObs = new(StringComparer.Ordinal);

        protected override void ConfigureProcess(ProcessStartInfo start)
        {
            start.Environment["GIT_FLUSH"] = "0";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("gc.auto=0");
        }

        private async Task RecordAsync(string repository, IReadOnlyList<string> arguments, LandingGitResult result)
        {
            var path = Path.Combine(root, $"protocol-git-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(new {
                repository, arguments, result.ExitCode, at = DateTime.UtcNow, pid = Environment.ProcessId }));
            File.Move(path + ".tmp", path);
        }

        private static string Key(string repository, IReadOnlyList<string> arguments)
            => Path.GetFullPath(repository) + "\0" + string.Join('\0', arguments);

        private static bool IsStableRead(IReadOnlyList<string> arguments)
            => arguments.Contains("--git-common-dir")
               || arguments.Contains("check-ref-format")
               || (arguments.Count >= 2 && arguments[0] == "remote" && arguments[1] == "get-url");

        private static bool InvalidatesVolatile(IReadOnlyList<string> arguments)
        {
            if (arguments.Count > 1 && arguments[0] == "worktree" && arguments[1] != "list")
                return true;
            foreach (var argument in arguments)
            {
                if (argument is "rebase" or "merge" or "push" or "update-ref" or "add" or "remove"
                    or "commit" or "checkout" or "checkout-index" or "restore" or "reset")
                    return true;
            }
            return false;
        }

        public override async Task<LandingGitResult> UnregisterWorktreeAsync(string repository, string worktreePath,
            string gitDirectory, CancellationToken ct)
        {
            var result = await base.UnregisterWorktreeAsync(repository, worktreePath, gitDirectory, ct);
            // The drop is file I/O, not a worktree subcommand, so it does not clear the cached list.
            // The next read would still name the path and removal would restore an unregistered tree.
            if (result.Succeeded)
                lock (_gate) { _volatile.Clear(); }
            return result;
        }

        public override async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            var key = Key(repository, arguments);
            var stable = IsStableRead(arguments);
            lock (_gate)
            {
                if (stable && _stable.TryGetValue(key, out var cachedStable))
                    return cachedStable;
                if (!stable && !InvalidatesVolatile(arguments) && _volatile.TryGetValue(key, out var cached))
                    return cached;
            }

            var result = await base.RunAsync(repository, arguments, ct);
            await RecordAsync(repository, arguments, result);
            lock (_gate)
            {
                if (InvalidatesVolatile(arguments))
                {
                    _volatile.Clear();
                    if (arguments.Any(a => a is "push"))
                        _remoteObs.Clear();
                }
                else if (stable)
                    _stable[key] = result;
                else
                    _volatile[key] = result;
            }
            return result;
        }

        public override async Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments,
            Func<int, long, CancellationToken, Task> started, CancellationToken ct)
        {
            var result = await base.RunOwnedAsync(repository, arguments, started, ct);
            await RecordAsync(repository, arguments, result);
            lock (_gate)
            {
                _volatile.Clear();
                _remoteObs.Clear();
            }
            return result;
        }

        public override async Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef,
            string observationPrefix, CancellationToken ct)
        {
            var key = Path.GetFullPath(repository) + "\0" + sourceFullRef;
            lock (_gate)
            {
                if (_sourceObs.TryGetValue(key, out var cached) && cached.Accepted)
                    return cached;
            }
            var result = await base.ObserveSourceAsync(repository, sourceFullRef, observationPrefix, ct);
            lock (_gate)
            {
                if (result.Accepted)
                    _sourceObs[key] = result;
            }
            return result;
        }

        public override async Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination,
            string sourceSha, string observationRef, CancellationToken ct)
        {
            var key = Path.GetFullPath(repository) + "\0" + destination.FullRef + "\0" + sourceSha;
            lock (_gate)
            {
                if (_remoteObs.TryGetValue(key, out var cached) && cached.Reason is null)
                    return cached;
            }
            var result = await base.ObserveAsync(repository, destination, sourceSha, observationRef, ct);
            lock (_gate)
            {
                if (result.Reason is null)
                    _remoteObs[key] = result;
            }
            return result;
        }
    }

    private sealed class AcceptanceObserver(string root) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, onward) =>
            {
                var path = context.Request.Path.Value ?? "";
                if (context.Request.Method != "POST"
                    || !(path.EndsWith("/land", StringComparison.Ordinal) || path.EndsWith("/land/v2", StringComparison.Ordinal)))
                { await onward(); return; }
                var original = context.Response.Body;
                await using var capture = new MemoryStream();
                context.Response.Body = capture;
                try
                {
                    await onward();
                    if (context.Response.StatusCode == 202)
                    {
                        using var encoded = new MemoryStream(capture.ToArray());
                        using Stream decoded = context.Response.Headers.ContentEncoding.ToString() switch {
                            "br" => new System.IO.Compression.BrotliStream(encoded, System.IO.Compression.CompressionMode.Decompress),
                            "gzip" => new System.IO.Compression.GZipStream(encoded, System.IO.Compression.CompressionMode.Decompress),
                            _ => encoded };
                        using var reader = new StreamReader(decoded);
                        await File.WriteAllTextAsync(Path.Combine(root, "http-202.json"), await reader.ReadToEndAsync());
                    }
                    capture.Position = 0; await capture.CopyToAsync(original);
                }
                finally { context.Response.Body = original; }
            });
            next(app);
        };
    }
}
