using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A landed source whose guarded cleanup is due: a copy of a real publication cut with a cleanup journal row, and doubles for
/// the lock diagnostics, the delete probe and the clock. The case scripts what <c>git worktree remove</c> answers.
/// </summary>
internal sealed class GuardedRemovalHarness : IAsyncDisposable
{
    public LandingSafetyHarness H = null!;
    public DiagnosticsDouble Diagnostics { get; } = new();
    public ProbeDouble Probe { get; } = new();
    public RecordingClock Clock { get; } = new();
    public WorktreeCleanupContext Context = null!;
    public AgentTaskLanding Operation = null!;
    public string SourceSha = "";
    public int Removes;
    public bool Persistent, CleanFirst, Incomplete, Timeout;
    public Func<int, Task>? OnRemove;
    public Func<string, IReadOnlyList<string>, Task<LandingGitResult?>>? OtherCommand;
    public static async Task<GuardedRemovalHarness> CreateAsync(Func<LandingSafetyHarness, Task>? beforeRequest = null)
    {
        GuardedRemovalHarness? configured = null;
        void Configure(LandingSafetyHarness host)
        {
            var removal = new GuardedRemovalHarness { H = host };
            host.Clock = removal.Clock;
            host.ConfigureServices = services =>
            {
                services.AddSingleton<IWorktreeLockDiagnostics>(removal.Diagnostics);
                services.AddSingleton<IWorktreeDeleteAccessProbe>(removal.Probe);
            };
            configured = removal;
        }

        string? sourceSha = null;
        if (beforeRequest is null && !LandingEvidence.Enabled)
        {
            // Copy the publication cut before creating the cleanup journal or installing any case-specific hooks.
            await LandingHarnessSnapshot.CreateAsync("guarded-cleanup-publication-cut", Configure, async host =>
            {
                var preparedSha = await PreparePublicationCutAsync(host, null);
                (await host.OperationAsync()).ShouldNotBeNull().OriginalSourceSha.ShouldBe(preparedSha);
            });
        }
        else
        {
            var host = new LandingSafetyHarness();
            try
            {
                Configure(host);
                sourceSha = await PreparePublicationCutAsync(host, beforeRequest);
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        var h = configured.ShouldNotBeNull();
        h.Operation = (await h.H.OperationAsync()).ShouldNotBeNull();
        h.SourceSha = sourceSha ?? h.Operation.OriginalSourceSha.ShouldNotBeNull();
        await using var db = h.H.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.H.Fixture.TaskId && r.IsPending);
        var op = h.Operation;
        var row = await h.H.Services.GetRequiredService<IWorktreeCleanupJournal>().GetOrCreateAsync(new(request.Id, op.Id, op.TaskId,
            op.RepositoryPath, op.WorktreePath, op.CommonDirectory, op.GitDirectory, op.SourceFullRef, op.TargetFullRef, op.VerifiedSourceSha!, op.TargetBeforeSha), default);
        h.Context = new(row.Id, request.Id, op.Id, op.TaskId); h.Clock.Delays.Clear(); h.H.Fixture.Git.Trace.Clear();
        h.H.Fixture.Git.BeforeCommand = async (repo, args) => {
            if (args[0] == "worktree" && args[1] == "remove")
            {
                h.Removes++; if (h.OnRemove is not null) await h.OnRemove(h.Removes);
                if (h.Timeout) throw new TimeoutException("fixture_command_timeout");
                if (h.Incomplete) return new(0, "", "");
                if (h.Persistent || h.Removes == 1 && !h.CleanFirst) return new(h.Removes == 1 ? 128 : 1, "", "controlled_failure");
            }
            return h.OtherCommand is null ? null : await h.OtherCommand(repo, args);
        };
        return h;
    }

    private static async Task<string> PreparePublicationCutAsync(LandingSafetyHarness host,
        Func<LandingSafetyHarness, Task>? beforeRequest)
    {
        await host.InitializeAsync();
        var sourceSha = await host.AddSourceAsync();
        if (beforeRequest is not null) await beforeRequest(host);
        host.Fault.Phase = LandPhase.CleanupStarted;
        host.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingSafetyHarness.InjectedSaveFailure>(() => host.RunAsync());
        return sourceSha;
    }

    public async Task<WorktreeRemoval> RemoveAsync(bool context = true, CancellationToken ct = default)
    {
        await using var lease = await H.Services.GetRequiredService<IRepositoryMutationLease>().TryAcquireAsync(H.Fixture.Repository, ct);
        lease.ShouldNotBeNull();
        return await H.Services.GetRequiredService<IWorktreeManager>().TryRemoveAsync(new(WorktreeRemovalPurpose.Publication,
            H.Fixture.Coordinates, Operation.CommonDirectory, Operation.GitDirectory, SourceSha, Operation.TargetBeforeSha,
            Operation.Id, lease, CleanupContext: context ? Context : null), ct);
    }
    public string[] SetAsideTrees() => Directory.GetDirectories(Path.GetDirectoryName(H.Fixture.Source)!,
        "." + Path.GetFileName(H.Fixture.Source) + ".removing-*");
    public Task<WorktreeCleanupAttempt> RowAsync() => H.Services.GetRequiredService<IWorktreeCleanupJournal>().ReadAsync(Context, default);
    public ValueTask DisposeAsync() => H.DisposeAsync();

    internal sealed class DiagnosticsDouble : IWorktreeLockDiagnostics
    {
        public int Calls; public bool Owners; public Func<Task>? Before;
        public string OwnerName = "owned-holder", OwnerPath = ".";
        public async Task<WorktreeLockSnapshot> CaptureAsync(string root, CancellationToken ct)
        {
            Calls++; if (Before is not null) await Before(); ct.ThrowIfCancellationRequested();
            return new(Owners ? WorktreeLockStatus.OwnersObserved : WorktreeLockStatus.Unavailable,
                Owners ? "Observed" : "InsufficientPrivileges", DateTime.UtcNow, Owners ? [new(OwnerName, 4321, OwnerPath)] : []);
        }
    }
    internal sealed class ProbeDouble : IWorktreeDeleteAccessProbe
    {
        public int Calls; public int? Code = 32;
        public IReadOnlyList<WorktreeNativeObservation>? Observations;
        public Task<WorktreeNativeSnapshot> ObserveAsync(WorktreeProbeTarget target, IReadOnlyList<WorktreeLockOwner> owners, CancellationToken ct)
        { Calls++; ct.ThrowIfCancellationRequested(); return Task.FromResult(new WorktreeNativeSnapshot(WorktreeLockStatus.Partial,
            "ControlledObservation", Observations ?? [new("DeleteAccessOpen", ".", DateTime.UtcNow, Code is null, Code, true)])); }
    }
    internal sealed class RecordingClock : TimeProvider
    {
        private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _controlled = new();
        // These tests select retry policy over real Git, not the speed of this shared host.
        // UTC remains live for the persistence graph. Advance the monotonic allowance
        // explicitly in deadline tests; the ordinary 250 ms backoff still runs in real time.
        public bool Controlled = true;
        public void Advance(TimeSpan amount) => _controlled.Advance(amount);
        public override long GetTimestamp() => Controlled ? _controlled.GetTimestamp() : base.GetTimestamp();
        public override long TimestampFrequency => Controlled ? _controlled.TimestampFrequency : base.TimestampFrequency;
        public List<TimeSpan> Delays { get; } = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            return Controlled && dueTime != TimeSpan.FromMilliseconds(250)
                ? _controlled.CreateTimer(callback, state, dueTime, period)
                : TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }
}
