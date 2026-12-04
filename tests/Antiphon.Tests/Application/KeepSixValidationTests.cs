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
public sealed class KeepSixValidationTests
{
    private readonly InMemoryDatabase _database = new();

    [Test]
    public async Task put_rejects_a_non_human_provenance()
    {
        var error = await Should.ThrowAsync<BadRequestException>(() =>
            Service().PutAsync(Guid.NewGuid(), new PutKeepSixRequest(0, true, 6, "not an operator", "Auto"), default));
        error.Message.ShouldBe("provenance must be Human.");
    }

    [Test]
    public async Task put_rejects_a_target_outside_one_to_twenty_four()
    {
        var service = Service();
        foreach (var target in new[] { 0, 25 })
        {
            var error = await Should.ThrowAsync<BadRequestException>(() =>
                service.PutAsync(Guid.NewGuid(), new PutKeepSixRequest(0, true, target, "out of range", "Human"), default));
            error.Message.ShouldBe("target must be from 1 to 24.");
        }
    }

    private KeepSixService Service() =>
        new(new UnusedStore(), _database.OpenUnitOfWork(), new InMemorySetBasedWriter(_database),
            TimeProvider.System, null!, null!, null!);

    // Invalid input is rejected before any database operation, including population lookup.
    private sealed class UnusedStore : IKeepSixStore
    {
        public Task<List<Agent>> ReadPopulationAsync(string bundle, AgentTaskRole specialistRole, CancellationToken ct) =>
            throw new InvalidOperationException("Invalid input must be rejected before querying the population.");
        public Task<Dictionary<Guid, KeepSixOrchestrator>> ReadRowsAsync(Guid[] agentIds, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<KeepSixOrchestrator?> FindForWriteAsync(Guid agentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public void Add(KeepSixOrchestrator row) => throw new NotSupportedException();
        public Task SaveSettingsAsync(long expectedRevision, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveExistingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasTaskTokenAsync(Guid agentId, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasStandingTokenAsync(Guid agentId, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasSessionTokenAsync(Guid sessionId, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadPendingReminderIdsAsync(Guid sessionId, string header, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
