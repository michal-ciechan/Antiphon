using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class InterimVerificationAdmissionUnitTests
{
    [Test]
    public async Task C544_ExplicitBaselineRequired()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new AdmissionStore();
        var policy = new InterimVerificationPolicy(store, work, new InMemoryRowLocks(work),
            new UnusedReadiness(), TimeProvider.System);
        var subjectId = Guid.NewGuid();
        var input = new InterimVerificationPolicy.AdmissionInput(
            AgentTaskKind.Worker, AgentTaskRole.Review, WorkspaceMode.ReadOnly,
            Guid.NewGuid(), null, null, null, null, subjectId, null,
            new VerificationSelectionReference("docs/selection.md", new string('a', 40), "Selection"));

        await ExpectMissingIdentityAsync(input, "first-round-without-baseline");
        store.Baseline = new StageOutcome
        {
            Id = Guid.NewGuid(), SubjectTaskId = subjectId, Stage = OrchestrationStage.Review,
            Outcome = StageOutcomeKind.Clean, OrdinaryScopeCompleted = VerificationScope.Full,
            CommissionedRound = VerificationRound.Final,
        };
        await ExpectMissingIdentityAsync(input with { SubjectTaskId = null, BaselineOutcomeId = store.Baseline.Id }, "missing-subject");
        await ExpectMissingIdentityAsync(input, "missing-baseline");
        await ExpectMissingIdentityAsync(input with { SubjectTaskId = null }, "both-missing");

        async Task ExpectMissingIdentityAsync(InterimVerificationPolicy.AdmissionInput request, string row)
        {
            var error = await Should.ThrowAsync<ValidationException>(() => policy.AdmitAsync(request, default), row);
            error.Code.ShouldBe(InterimVerificationPolicy.BaselineInvalidCode, row);
        }
    }

    // Identity validation must precede any persisted policy or subject lookup.
    private sealed class AdmissionStore : IInterimVerificationStore
    {
        public StageOutcome? Baseline { get; set; }

        public Task<StageOutcome?> FindOutcomeAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Baseline?.Id == id ? Baseline : null);

        public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask> ReloadOwnerAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasPendingLandAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentTaskLanding>> ListLandingsAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasSuccessorAsync(Guid outcomeId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class UnusedReadiness : IInterimVerificationReadinessReader
    {
        public Task<InterimReadiness> ReadAsync(string? repositoryPath, Guid? projectId, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
