using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2441. A Review that settled while the repository lease was busy stores a Pending sync
/// (<c>runner_sync_lease_busy</c>) and mints a sync debt. Once the sweep confirms that debt Ready
/// at the observed tip, the named rebind accepts that later confirmation; without a Ready debt for
/// the same settlement it still refuses <c>stored_sync_unconfirmed</c>.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2441ReviewRebindAfterLeaseBusyTests
{
    private const string Unconfirmed = "review_evidence_rebind_stored_sync_unconfirmed";

    private const string Mirrored = "mirrored";

    /// <param name="mirror">
    /// The Review checkout's inspected tip. <see cref="Mirrored"/> stores the observed tip itself, the
    /// legitimate lease-busy shape; null stores an uninspected mirror; anything else is that tip.
    /// </param>
    private static async Task<int> LeaseBusySettlementAsync(ReviewRecoveryWorld w, bool mirrorDirty = false,
        string? mirror = Mirrored, string? mirrorInspection = null)
    {
        var attempt = 0;
        await w.ChangeAsync(t =>
        {
            attempt = t.Attempt;
            var evidence = TaskProgressJson.TryReadEvidence(t.CompletionProgressEvidenceJson)!;
            t.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(evidence with
            {
                // The shape settlement stores when the lease was busy: observed, never confirmed.
                RemoteSync = new RemoteSyncEvidence(t.Attempt, RemoteSettlementSyncState.Pending,
                    "refs/heads/" + w.World.Git.Branch, ObservedSha: w.World.Git.Baseline, ConfirmedSha: null,
                    Reason: RemoteSettlementSyncReasons.LeaseBusy,
                    MirrorSha: mirror == Mirrored ? w.World.Git.Baseline : mirror, MirrorDirty: mirrorDirty,
                    MirrorPushed: true, MirrorInspection: mirrorInspection),
            });
        });
        return attempt;
    }

    private static async Task<Guid> DebtAsync(ReviewRecoveryWorld w, int attempt, Action<AgentTaskSyncDebt>? change = null)
    {
        var now = DateTime.UtcNow;
        var debt = new AgentTaskSyncDebt
        {
            Id = Guid.NewGuid(), TaskId = w.ReviewId, Attempt = attempt, SettlementEventId = w.EventId,
            FullRef = "refs/heads/" + w.World.Git.Branch, BaselineSha = w.World.Git.Baseline,
            SourceSha = w.World.Git.Baseline, ConfirmedSha = w.World.Git.Baseline,
            State = AgentTaskSyncDebtState.Ready, ReasonCode = RemoteSettlementSyncReasons.SettlementSyncReady,
            Attempts = 1, SourceReadyAt = now, CreatedAt = now, UpdatedAt = now,
        };
        change?.Invoke(debt);
        await using var db = w.Db();
        db.AgentTaskSyncDebts.Add(debt);
        await db.SaveChangesAsync();
        return debt.Id;
    }

    [Test]
    public async Task C2441_Ready_debt_after_lease_busy_settlement_binds()
    {
        await using var w = await ReviewRecoveryWorld.CreateAsync();
        var attempt = await LeaseBusySettlementAsync(w);
        await DebtAsync(w, attempt);

        var receipt = await w.RecoverAsync();

        receipt.Disposition.ShouldBe("bound");
        receipt.SubjectTaskId.ShouldBe(w.SubjectId);
        receipt.ReviewedSourceSha.ShouldBe(w.World.Git.Baseline);
        var row = (await w.RowsAsync()).Single(o => o.Id == receipt.ReviewEvidenceId);
        row.SupersedesId.ShouldBe(w.OldId);
        row.ReviewedSourceClean.ShouldBe(true);
        row.OrdinaryScopeCompleted.ShouldBe(VerificationScope.Full);
        ReviewRebindProvenance.TryParse(row.Ref)!.ConfirmedReviewSha.ShouldBe(w.World.Git.Baseline);
    }

    [Test]
    public async Task C2441_Bind_audit_names_the_standing_in_debt()
    {
        await using var w = await ReviewRecoveryWorld.CreateAsync();
        var attempt = await LeaseBusySettlementAsync(w);
        var debtId = await DebtAsync(w, attempt);

        var receipt = await w.RecoverAsync();

        receipt.Disposition.ShouldBe("bound");
        using var audit = System.Text.Json.JsonDocument.Parse((await w.AuditsAsync()).ShouldHaveSingleItem().Detail!);
        audit.RootElement.GetProperty("syncDebtId").GetGuid().ShouldBe(debtId);
    }

    [Test]
    public async Task C2441_Pending_without_ready_debt_still_refuses()
    {
        await using var w = await ReviewRecoveryWorld.CreateAsync();
        await LeaseBusySettlementAsync(w);
        (await Should.ThrowAsync<ConflictException>(() => w.RecoverAsync())).Code.ShouldBe(Unconfirmed);
        await w.UnchangedAsync("no debt");
    }

    [Test]
    [Arguments("pending")]
    [Arguments("held")]
    [Arguments("other-attempt")]
    [Arguments("other-event")]
    [Arguments("other-ref")]
    [Arguments("confirmed-elsewhere")]
    [Arguments("source-elsewhere")]
    [Arguments("mirror-dirty")]
    // Review D-1: the Review checkout must have been at the observed tip the debt confirms. A mirror
    // pushed at X while the re-read saw Y (RemoteWorkspaceService lease-busy Pending) never binds Y.
    [Arguments("mirror-elsewhere")]
    [Arguments("mirror-uninspected")]
    [Arguments("mirror-inspection-refused")]
    public async Task C2441_Ready_debt_must_confirm_this_settlement(string invalid)
    {
        await using var w = await ReviewRecoveryWorld.CreateAsync();
        var other = new string('a', 40);
        var attempt = await LeaseBusySettlementAsync(w, mirrorDirty: invalid == "mirror-dirty",
            mirror: invalid switch { "mirror-elsewhere" => new string('b', 40), "mirror-uninspected" => null, _ => Mirrored },
            mirrorInspection: invalid switch
            {
                "mirror-uninspected" => RemoteSettlementSyncReasons.InspectionUnavailable,
                "mirror-inspection-refused" => RemoteSettlementSyncReasons.MirrorUnavailable,
                _ => null,
            });
        await DebtAsync(w, invalid == "other-attempt" ? attempt + 1 : attempt, d =>
        {
            switch (invalid)
            {
                case "pending": d.State = AgentTaskSyncDebtState.Pending; d.ConfirmedSha = null; break;
                case "held": d.State = AgentTaskSyncDebtState.Held; break;
                case "other-event": d.SettlementEventId = Guid.NewGuid(); break;
                case "other-ref": d.FullRef = "refs/heads/other"; break;
                case "confirmed-elsewhere": d.ConfirmedSha = other; break;
                case "source-elsewhere": d.SourceSha = other; d.ConfirmedSha = other; break;
            }
        });
        (await Should.ThrowAsync<ConflictException>(() => w.RecoverAsync())).Code.ShouldBe(Unconfirmed, invalid);
        await w.UnchangedAsync(invalid);
    }
}
