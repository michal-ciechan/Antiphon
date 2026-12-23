using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardWorktreeMirrorReceiptUnitTests
{
    [Test]
    public Task C1032_ReceiptMustMatchProofAndRemoval() =>
        ReceiptVectorsAsync("schemaVersion", "expectedHeadSha", "preservationProofDigest", "artifactProofDigest", "disposalPolicyDigest", "disposition", "setAsideIdentity", "journalIdentity", "directoryRemoved", "registrationRemoved");

    private static async Task ReceiptVectorsAsync(params string[] fields)
    {
        foreach (var field in fields)
        foreach (var shape in new[] { "altered", "missing" })
        {
            await AssertRefusedAsync(receipt =>
            {
                var json = System.Text.Json.JsonSerializer.SerializeToNode(receipt, PhoneHomeFraming.Json)!.AsObject();
                var old = json[field]!.ToJsonString();
                if (shape == "missing") json.Remove(field);
                else json[field] = old == "true" ? System.Text.Json.Nodes.JsonValue.Create(false)
                    : old.StartsWith('"') ? System.Text.Json.Nodes.JsonValue.Create(field.EndsWith("Id") && Guid.TryParse(json[field]!.GetValue<string>(), out _) ? Guid.NewGuid().ToString("D") : "mismatch")
                    : System.Text.Json.Nodes.JsonValue.Create(999);
                return json.Deserialize<CompletedCardWorkspaceReceipt>(PhoneHomeFraming.Json);
            }, field);
        }
    }

    private static async Task AssertRefusedAsync(
        Func<CompletedCardWorkspaceReceipt, CompletedCardWorkspaceReceipt?> alter, string? field = null)
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var storeId = Guid.NewGuid();
        var sha = new string('a', 40);
        var binding = new CompletedCardWorkspaceBinding(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(),
            "runner", storeId.ToString("D"), "repo", "/common", "/git", "/tree", "refs/heads/topic", sha);
        var command = new CompletedCardWorkspaceCommand(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "CardDone", binding,
            new CompletedCardWorkspaceProof(sha, "repo", "refs/heads/master", sha, "Contained", "proof", sha, null),
            "report", "artifact", "policy", [], []);
        var request = JsonSerializer.Serialize(command, PhoneHomeFraming.Json);
        var digest = CompletedCardWorkspaceContract.CanonicalDigest(request);
        var receipt = new CompletedCardWorkspaceReceipt(1, command.CardId, command.DoneRevisionId,
            command.TargetId, command.EndpointId, command.OperationId, binding.TaskId, binding.Attempt,
            binding.BindingId, binding.PreparationId, binding.RunnerId, binding.RunnerStoreId,
            binding.RepositoryIdentity, binding.CommonDirectory, binding.GitDirectory, binding.WorktreePath,
            binding.SourceFullRef, sha, sha,
            CompletedCardWorkspaceContract.CanonicalDigest(JsonSerializer.Serialize(command.Proof, PhoneHomeFraming.Json)),
            command.ArtifactProofDigest, command.DisposalPolicyDigest, command.Disposition,
            binding.WorktreePath + ".cleanup-" + command.OperationId.ToString("N"),
            command.OperationId.ToString("D") + ":" + digest, true, true);
        var endpoint = new CardWorktreeCleanupEndpoint
        {
            Id = command.EndpointId, TargetId = command.TargetId, OperationId = command.OperationId,
            RunnerId = binding.RunnerId, RunnerStoreId = binding.RunnerStoreId, MirrorBinding = new(),
            Target = new() { Cleanup = new() { DoneAt = now } },
            State = CardWorktreeCleanupEndpointState.IntentRecorded,
            ImmutableRequest = System.Text.Encoding.UTF8.GetBytes(request), RequestDigest = digest,
        };
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new ReplayStore(work, endpoint);
        var client = new ReplyClient(alter(receipt));
        var service = new CardWorktreeMirrorCleanupService(store, work, new RunnerDirectory(storeId),
            null!, null!, null!, TimeProvider.System,
            Options.Create(new WorktreeResidueSettings { Execute = true, CardDoneAfterUtc = "2025-01-01T00:00:00Z" }), client);

        var result = await service.TryAsync(endpoint.Id, null, default);
        client.Sent.ShouldBe(command.OperationId);
        result.Complete.ShouldBeFalse(field);
        result.Reason.ShouldBe("receipt_mismatch", field);
        var saved = store.Rows.FirstOrDefault(e => e.Id == endpoint.Id).ShouldNotBeNull();
        saved.State.ShouldBe(CardWorktreeCleanupEndpointState.Refused, field);
        saved.ImportedReceipt.ShouldBeNull(field);
    }

    private sealed class ReplayStore : ICardWorktreeMirrorCleanupStore, IAsyncDisposable
    {
        private CardWorktreeCleanupEndpoint? _loaded;
        private int _sending;
        public InMemoryRows<CardWorktreeCleanupEndpoint> Rows { get; }

        public ReplayStore(InMemoryUnitOfWork work, CardWorktreeCleanupEndpoint endpoint)
        {
            Rows = work.Database.Table(new InMemoryRows<CardWorktreeCleanupEndpoint>(e => e.Id), e => e.Id);
            Rows.Insert(endpoint);
            work.Participate(() => Rows.Update(_loaded!), () => _loaded = null);
        }

        public Task<CardWorktreeCleanupEndpoint> GetEndpointAsync(Guid endpointId, CancellationToken ct) =>
            Task.FromResult(_loaded = Rows.FirstOrDefault(e => e.Id == endpointId).ShouldNotBeNull());

        public Task<IAsyncDisposable?> TryClaimSendAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable?>(Rows.FirstOrDefault(e => e.Id == endpoint.Id)?.ConcurrencyToken == endpoint.ConcurrencyToken
                && Interlocked.Exchange(ref _sending, 1) == 0 ? this : null);

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _sending, 0);
            return ValueTask.CompletedTask;
        }

        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<AgentTask?>(new AgentTask { Id = id });

        public Task<bool?> FindPreviewAsync(Guid run, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask> GetTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card> LockCardAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CardWorktreeCleanupEndpoint> LockEndpointAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask> LockTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadEndpointAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskWorktreeMirrorBinding> GetBindingAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card> GetCardAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> LatestDoneRevisionIdAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasActiveLandingAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasConfirmedPublicationAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<WorkspaceUseReservation>> ListActiveReservationsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentTaskLanding>> ListActiveLandingsAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public void AddReservation(WorkspaceUseReservation reservation) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct) => throw new NotSupportedException();
        public ICardWorktreeMirrorAdmissionLock MeasureAdmissionLock() => throw new NotSupportedException();
    }

    private sealed class ReplyClient(CompletedCardWorkspaceReceipt? receipt) : ICompletedCardWorkspaceClient
    {
        public Guid? Sent { get; private set; }

        public Task<CompletedCardWorkspaceInspectionResponse> InspectCompletedCardWorkspaceAsync(
            CompletedCardWorkspaceInspectRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<CompletedCardWorkspaceRemovalResponse> RemoveCompletedCardWorkspaceAsync(
            CompletedCardWorkspaceCommand command, CancellationToken ct)
        {
            Sent = command.OperationId;
            return Task.FromResult(new CompletedCardWorkspaceRemovalResponse(true, null, receipt));
        }
    }

    private sealed class RunnerDirectory(Guid storeId) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<string> KnownRunnerIds => ["runner"];
        public Guid? GetLiveStoreId(string? runnerId) => runnerId == "runner" ? storeId : null;
    }
}
