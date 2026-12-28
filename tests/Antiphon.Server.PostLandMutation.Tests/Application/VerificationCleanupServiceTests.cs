using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0604 D-19 (Cut B), S11. The two branches cleanup grew for a task bound to a REMOTE
/// runner, each of which has a silent failure mode if it falls through to the desktop:
///
/// <list type="bullet">
/// <item>G-33: custody is read from the runner the task is bound to. The local client never held
/// the execution, so it would answer a confident "unsupported backend" and the cleanup would
/// mark a perfectly good execution Unknown.</item>
/// <item>G-38: the snapshot lives on the runner, so its removal goes through the workspace seam.
/// <c>IWorktreeManager.TryRemoveAsync</c> against a desktop path that was never created would
/// report a clean removal of nothing -- a false "residue: null".</item>
/// </list>
///
/// </summary>
[Category("Unit")]
public sealed class VerificationCleanupServiceTests
{
    private const string RemoteRunner = "fixture-remote";

    [Test]
    public async Task Remote_task_custody_read_uses_bound_runner()
    {
        var fixture = new CleanupFixture();
        var asked = new List<(VerificationExecutionBinding Binding, bool Seal)>();
        var runner = new FakeSessionRunnerClient
        {
            VerificationCustody = (binding, seal, _) =>
            {
                asked.Add((binding, seal));
                return Task.FromResult(new VerificationCustodyStatus(binding, VerificationCustodyState.Unknown, "host_lost"));
            },
        };
        var runners = new SingleRunnerDirectory(runner, RemoteRunner);

        var result = await fixture.Service(runners, new RecordingWorkspaceDirectory())
            .CleanupAsync(fixture.TaskId, default);

        runners.Resolved.ShouldBe([RemoteRunner]);
        asked.ShouldBe([(fixture.Binding, true)]);
        result.Residue.ShouldNotBeNull();
        result.Residue.ShouldContain("host_lost");
        var execution = fixture.Executions.Snapshot().Single();
        execution.ReceiptBytes.ShouldBeNull("an unreachable custody read never becomes terminal evidence");
        execution.CustodyReason.ShouldContain("Unknown");
    }

    [Test]
    public async Task Remote_removal_goes_through_workspace_seam()
    {
        var fixture = new CleanupFixture(importReceipt: true);
        var workspace = new RecordingWorkspaceDirectory
        {
            Restoration = fixture.RestorationBytes(new VerificationOutput("evidence/report.md", new string('b', 64))),
            Removal = new(Unregistered: true, DirectoryGone: true, BranchDeleted: true, Residue: null),
        };
        var runners = new SingleRunnerDirectory(new FakeSessionRunnerClient(), RemoteRunner);

        var result = await fixture.Service(runners, workspace).CleanupAsync(fixture.TaskId, default);

        result.Residue.ShouldBeNull();
        result.DirectoryGone.ShouldBeTrue();
        result.BranchDeleted.ShouldBeTrue();
        workspace.Resolved.ShouldBe([RemoteRunner]);
        workspace.RemoveCalls.Count.ShouldBe(1);
        workspace.RemoveCalls[0].Coordinates.ShouldBe(fixture.Binding.Creation);
        workspace.RemoveCalls[0].ExpectedOutputs.ShouldBe(["evidence/report.md"]);
        workspace.ReadRestorationCalls.Count.ShouldBe(1);
        workspace.ReadRestorationCalls[0].TaskId.ShouldBe(fixture.TaskId);
        runners.Resolved.ShouldBeEmpty("a valid imported receipt makes another runner custody read unnecessary");

        var task = fixture.Tasks.Snapshot().Single();
        task.VerificationDirectoryRemoved.ShouldBeTrue();
        task.VerificationBranchRemoved.ShouldBeTrue();
        task.VerificationCleanupResidue.ShouldBeNull();
    }

    [Test]
    public async Task Remote_removal_without_a_restoration_record_refuses()
    {
        var fixture = new CleanupFixture(importReceipt: true);
        var workspace = new RecordingWorkspaceDirectory();
        var runners = new SingleRunnerDirectory(new FakeSessionRunnerClient(), RemoteRunner);

        var result = await fixture.Service(runners, workspace).CleanupAsync(fixture.TaskId, default);

        result.Residue.ShouldBe("verification_restoration_missing_or_mismatched");
        workspace.RemoveCalls.ShouldBeEmpty();
        fixture.Tasks.Snapshot().Single().VerificationDirectoryRemoved.ShouldBeFalse();
    }

    private sealed class CleanupFixture : IVerificationCleanupStore
    {
        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
        private readonly InMemoryDatabase _database = new();
        private readonly InMemoryUnitOfWork _unitOfWork;
        private AgentTask? _task;

        public CleanupFixture(bool importReceipt = false)
        {
            _database.Table(Tasks, task => task.Id);
            _database.Table(Executions, execution => execution.Id);
            _unitOfWork = _database.OpenUnitOfWork();
            _unitOfWork.Participate(() =>
            {
                if (_task is not null)
                    Tasks.Update(_task);
            }, () => _task = null);

            var now = DateTime.UtcNow;
            var creation = new VerificationCreationCoordinates("repo", "common", "snapshot", "gitdir", "branch", Guid.NewGuid());
            Binding = new(Guid.NewGuid(), new(TaskId, Guid.NewGuid(), new string('a', 40)),
                new(Guid.NewGuid(), now), creation, VerificationCustodyBackends.WindowsJob, Guid.NewGuid());
            Tasks.Insert(new AgentTask
            {
                Id = TaskId, RunnerId = RemoteRunner, Role = AgentTaskRole.Mutation, Workspace = WorkspaceMode.Worktree,
                Status = AgentTaskStatus.Succeeded, SourceLandingOperationId = Binding.Source.SourceOperationId,
                SourceLandingSha = Binding.Source.LandedSha, VerificationCustodyContractVersion = 1,
                VerificationCreationJson = JsonSerializer.Serialize(creation), VerificationExecutionRevision = 1,
            });
            var execution = new VerificationExecution
            {
                Id = Binding.ExecutionId, TaskId = TaskId, SourceLandingOperationId = Binding.Source.SourceOperationId,
                SessionId = Binding.Generation.SessionId, AcceptedStartedAt = now, BindingJson = JsonSerializer.Serialize(Binding),
            };
            if (importReceipt)
            {
                var host = new VerificationHostIdentity(Binding.RunnerStoreId, Guid.NewGuid(), Guid.NewGuid(), 123, now);
                var receipt = new VerificationCustodyReceipt(1, Binding, host, 3, now, now,
                    VerificationCustodyBackends.JobObjectAccounting, 0, true, VerificationCustodyState.Exited, 124, now);
                execution.ReceiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt, WebJson);
                execution.ReceiptDigest = Convert.ToHexString(SHA256.HashData(execution.ReceiptBytes));
                execution.HostIdentityJson = JsonSerializer.Serialize(host);
                execution.ReceiptImportedAt = now;
            }
            Executions.Insert(execution);
        }

        public Guid TaskId { get; } = Guid.NewGuid();
        public VerificationExecutionBinding Binding { get; }
        public InMemoryRows<AgentTask> Tasks { get; } = new(t => t.Id);
        public InMemoryRows<VerificationExecution> Executions { get; } = new(e => e.Id);

        public byte[] RestorationBytes(params VerificationOutput[] outputs) =>
            JsonSerializer.SerializeToUtf8Bytes(new VerificationRestoration(1, Binding.Source, Binding.Creation.CreationId,
                true, "restored", new string('c', 64), outputs), WebJson);

        // This fixture exercises remote cleanup only. A desktop fallback fails on its first I/O call.
        public VerificationCleanupService Service(ISessionRunnerDirectory runners, IVerificationWorkspaceDirectory workspaces) =>
            new(this, _unitOfWork, new InMemoryRowLocks(_unitOfWork), new InMemorySetBasedWriter(_database),
                null!, runners, null!, null!, TimeProvider.System, workspaces);

        public Task<AgentTask> ReloadTaskAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(_task = Tasks.Snapshot().Single(task => task.Id == taskId));

        public Task<List<Guid>> ListExecutionIdsAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(Executions.Snapshot().Where(e => e.TaskId == taskId).Select(e => e.Id).ToList());

        public Task<VerificationExecution?> FindExecutionAsync(Guid taskId, Guid executionId, CancellationToken ct) =>
            Task.FromResult(Executions.FirstOrDefault(e => e.Id == executionId && e.TaskId == taskId));

        public Task<VerificationExecution> ReloadExecutionAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException("Receipt import stays on Postgres.");
    }

    internal sealed class RecordingWorkspaceDirectory : IVerificationWorkspaceDirectory, IVerificationWorkspace
    {
        public List<string?> Resolved { get; } = [];
        public List<(VerificationCreationCoordinates Coordinates, string ExpectedSha, IReadOnlyList<string> ExpectedOutputs)>
            RemoveCalls { get; } = [];
        public List<(string CommonGitDirectory, Guid OperationId, Guid TaskId)> ReadRestorationCalls { get; } = [];
        public byte[]? Restoration { get; set; }
        public VerificationWorkspaceRemoval Removal { get; set; } = new(false, false, false, "not_configured");

        public IVerificationWorkspace Resolve(string? runnerId)
        {
            Resolved.Add(runnerId);
            return this;
        }

        public Task<byte[]?> ReadRestorationAsync(string commonGitDirectory, Guid sourceOperationId,
            Guid taskId, CancellationToken ct)
        {
            ReadRestorationCalls.Add((commonGitDirectory, sourceOperationId, taskId));
            return Task.FromResult(Restoration);
        }

        public Task<VerificationWorkspaceRemoval> RemoveAsync(VerificationCreationCoordinates coordinates,
            string expectedSha, IReadOnlyList<string> expectedOutputs, CancellationToken ct)
        {
            RemoveCalls.Add((coordinates, expectedSha, expectedOutputs));
            return Task.FromResult(Removal);
        }

        public Task<VerificationWorkspaceCreation> CreateAsync(string repositoryPath, string identifier,
            string landedSha, CancellationToken ct) =>
            throw new NotSupportedException("cleanup never creates a workspace");

        public Task<VerificationWorkspaceValidation> ValidateAsync(VerificationCreationCoordinates coordinates,
            string landedSha, CancellationToken ct) =>
            throw new NotSupportedException("cleanup never validates a workspace");

        public Task<VerificationWorkspaceInspection> InspectAsync(string worktreePath, CancellationToken ct) =>
            throw new NotSupportedException("cleanup never inspects a workspace");
    }
}
