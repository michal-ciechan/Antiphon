using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ExpectationNudgeDeliveryUnitTests
{
    [Test]
    public async Task C650_Config_disable_change_and_expiry_cancel_stale_unsent_work()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var directive = new ExpectationDirectiveSettings
        {
            Id = "tonight", Enabled = true, OperatorChannelId = Guid.NewGuid(),
            ActiveUntilUtc = now.AddHours(1),
        };
        var channelId = directive.OperatorChannelId;
        const string originalAddress = "telegram\u001foriginal";
        var nudge = new ExpectationNudge
        {
            Id = Guid.NewGuid(), DirectiveId = directive.Id,
            ConfigDigest = ExpectationDirectiveDigest.Compute(directive, resolvedOperatorAddress: originalAddress),
        };
        var store = new SeededStore(nudge, channelId, originalAddress);
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var service = new ExpectationNudgeDeliveryService(store, work, new InMemorySetBasedWriter(work.Database),
            new RefusingSender(), new FakeTimeProvider(now));

        directive.Enabled = false;
        await AssertInactiveAsync();
        directive.Enabled = true;
        directive.OperatorChannelId = Guid.NewGuid();
        await AssertInactiveAsync();
        directive.OperatorChannelId = channelId;
        store.Address = "telegram\u001fmoved";
        await AssertInactiveAsync();
        store.Address = originalAddress;
        directive.ActiveUntilUtc = now.AddSeconds(-1);
        await AssertInactiveAsync();

        async Task AssertInactiveAsync()
        {
            var delivery = await service.DeliverAsync(directive, nudge.Id, CancellationToken.None);
            delivery.Reason.ShouldBe("directive_inactive_or_changed");
            delivery.Outcome.ShouldBeNull();
        }
    }

    private sealed class SeededStore(ExpectationNudge nudge, Guid channelId, string address) : IExpectationNudgeDeliveryStore
    {
        public string Address { get; set; } = address;

        public Task<ExpectationNudge?> FindNudgeAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<ExpectationNudge?>(id == nudge.Id ? nudge : null);

        public Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing,
            CancellationToken ct) =>
            Task.FromResult(ExpectationDirectiveDigest.Compute(directive, timing,
                directive.OperatorChannelId == channelId ? Address : null));

        public Task<ExpectationNudgeAgent?> FindAgentAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExpectationNudgeSession?> FindSessionAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTime?> ReadSessionStartAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExpectationNudgeReceiptCandidate>> ListReceiptCandidatesAsync(Guid sessionId, long floor,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<int> SetDebtOutcomeAsync(Guid id, ExpectationAttemptState from, ExpectationAttemptState to, DateTime now,
            CancellationToken ct) => throw new NotSupportedException();
        public Task AddAuditAsync(Guid id, string text, string author, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ExpectationNudgeAuditTarget> ReadHoldAuditTargetAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task AddHoldAuditAsync(ExpectationNudgeAuditTarget target, string text, string author, DateTime now,
            CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class RefusingSender : IExpectationPromptSender
    {
        public Task<ExpectationSendResult> SendAsync(Guid sessionId, DateTime generation, Guid agentId,
            string body, Func<ExpectationSendAttempt, CancellationToken, Task<bool>> commitAttempt,
            CancellationToken ct, Func<ExpectationSendResult, CancellationToken, Task>? recordOutcome = null) =>
            throw new InvalidOperationException("Inactive directive sent a prompt.");
    }
}
