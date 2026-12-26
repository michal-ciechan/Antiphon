using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ExpectationLedgerPolicyTests
{
    private const string DirectiveId = "tonight";
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Body = "Dispatch is fenced on the repository journal. Inspect ownership before any restart; do not treat HeldAged as the prompt.";
    private static readonly DateTime Scan = new(2026, 9, 24, 2, 6, 23, DateTimeKind.Utc);
    private static readonly DateTime NextNudge = new(2026, 9, 24, 2, 16, 23, DateTimeKind.Utc);
    private static readonly DateTime Generation = new(2026, 9, 24, 2, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C650_Reload_keeps_clocks_and_attempt_identity()
    {
        var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
        var store = new InMemoryExpectationLedgerStore(unitOfWork);
        var sessionId = Guid.NewGuid();
        var request = new ExpectationNudgeRequest(DirectiveId, Digest, ExpectationEpisodeKind.SilentInFlight,
            "repo:antiphon", "silent after dispatch", Body, Guid.NewGuid(), Guid.NewGuid(), [Guid.NewGuid()],
            sessionId, Generation, 42, Scan, NextNudge, Scan);
        var ledger = new ExpectationLedger(store, unitOfWork,
            new FakeTimeProvider(new DateTimeOffset(Scan, TimeSpan.Zero)), new MockEventBus());
        await ledger.CommitNudgeAsync(request, CancellationToken.None);

        unitOfWork.Discard();
        var state = store.States.Snapshot().Single();
        state.DirectiveId.ShouldBe(DirectiveId);
        state.ConfigDigest.ShouldBe(Digest);
        state.LastSuccessfulScanAt.ShouldNotBeNull();
        state.LastSuccessfulScanAt!.Value.ShouldBe(Scan, TimeSpan.FromMilliseconds(1));
        state.NextNudgeAt.ShouldNotBeNull();
        state.NextNudgeAt!.Value.ShouldBe(NextNudge, TimeSpan.FromMilliseconds(1));

        var nudge = store.Nudges.Snapshot().Single();
        nudge.Ordinal.ShouldBe(1);
        nudge.Body.ShouldBe(Body);
        nudge.BodyDigest.ShouldBe(Sha256(Body));
        nudge.DestinationSessionId.ShouldBe(sessionId);
        nudge.DestinationGeneration.ShouldNotBeNull();
        nudge.DestinationGeneration!.Value.ShouldBe(Generation, TimeSpan.FromMilliseconds(1));
        nudge.BaselineSequence.ShouldBe(42);
        nudge.AttemptState.ShouldBe(ExpectationAttemptState.None);
        var comment = store.Comments.Snapshot().Single(row => row.Id == nudge.AuditCommentId);
        comment.Body.ShouldContain(nudge.Id.ToString("D"));
        var episode = store.Episodes.Snapshot().Single();
        episode.FirstObservedAt.ShouldBe(Scan, TimeSpan.FromMilliseconds(1));
        episode.LastObservedAt.ShouldBe(Scan, TimeSpan.FromMilliseconds(1));
    }

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
