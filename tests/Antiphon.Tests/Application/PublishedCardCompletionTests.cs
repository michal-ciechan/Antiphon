using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class PublishedCardCompletionTests
{
    [Test]
    public async Task C1281_ReadyForRelease()
    {
        await using var w = await World.CreateAsync(publish: false);
        await w.WriteAsync();
        await using var db = w.Db();
        var view = await new CardCompletionAcceptanceService(new CardCompletionAcceptanceStore(db),
            new EfUnitOfWork(db), new EfRowLocks(db),
            new CardCompletionReviewEvidence(db), TimeProvider.System).GetAsync(w.CardId, default);
        view.Readiness.ShouldBe("ready for release", "ready-metadata-survives-restart");
        view.Acceptance!.ReviewedSourceSha.ShouldBe(w.SourceSha);
        (await db.Cards.SingleAsync(c => c.Id == w.CardId)).Status.ShouldBe(CardStatus.Review, "ready-status-review");
        (await db.BoardColumns.CountAsync()).ShouldBe(2, "no-new-board-column");
        (await db.AgentSessions.CountAsync()).ShouldBe(0, "no-waiting-session");
        await Should.ThrowAsync<ConflictException>(() => w.CloseAsync());
    }

    [Test]
    public async Task Competing_acceptance_writes_serialize_at_the_card_revision()
    {
        await using var w = await World.CreateAsync(publish: false);

        async Task<string> WriteAsync()
        {
            try
            {
                await w.WriteAsync();
                return "saved";
            }
            catch (ConflictException error)
            {
                return error.Code;
            }
        }

        var results = await Task.WhenAll(WriteAsync(), WriteAsync());
        results.Count(result => result == "saved").ShouldBe(1);
        results.Count(result => result == "card_completion_acceptance_changed").ShouldBe(1);
        await using var db = w.Db();
        (await db.CardCompletionAcceptances.SingleAsync()).Revision.ShouldBe(1);
    }

    [Test]
    public async Task C1281_PublicationGate()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        var proposal = await w.ProposeAsync();
        await using (var db = w.Db())
        {
            var op = await db.AgentTaskLandings.SingleAsync(o => o.Id == w.Request.OperationId);
            var confirmed = op.RemoteConfirmedAt; op.RemoteConfirmedAt = null; await db.SaveChangesAsync();
            await w.RefusedAsync(proposal, "publication_unconfirmed", "unconfirmed-zero-done");
            op.RemoteConfirmedAt = confirmed; var ownerId = op.TaskId; op.TaskId = w.ReviewId; await db.SaveChangesAsync();
            await w.RefusedAsync(proposal, "publication_unconfirmed", "foreign-owner-zero-done");
            op.TaskId = ownerId; await db.SaveChangesAsync();
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == ownerId);
            owner.Role = AgentTaskRole.Plan; await db.SaveChangesAsync();
            await w.RefusedAsync(proposal, "implementation_owner_mismatch", "plan-only-zero-done");
            owner.Role = AgentTaskRole.Code; await db.SaveChangesAsync();
            var found = new StageOutcome { Id = Guid.NewGuid(), StageTaskId = w.ReviewId, SubjectTaskId = ownerId,
                Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Found, SupersedesId = w.EvidenceId };
            db.StageOutcomes.Add(found); await db.SaveChangesAsync();
            (await Should.ThrowAsync<ConflictException>(() => w.CompleteAsync(proposal))).Code.ShouldBe("review_evidence_superseded", "superseded-approval-zero-done");
            db.StageOutcomes.Remove(found); await db.SaveChangesAsync();
        }
        (await w.CompleteAsync(proposal)).Disposition.ShouldBe("completed", "confirmed-owner-closes");
    }

    [Test]
    public async Task C1281_Obligations()
    {
        await using var w = await World.CreateAsync();
        (await Should.ThrowAsync<ConflictException>(() => w.ProposeAsync())).Code.ShouldBe("card_completion_acceptance_missing", "acceptance-missing-zero-done");
        await w.PrepareAsync();
        var good = w.Request;
        var digest = new string('a', 64);
        foreach (var (request, reason, label) in new[]
        {
            (good with { EmptyObligationsDecision = null }, "empty_decision_missing", "explicit-empty-decision-required"),
            (good with { AcceptanceItems = [new("manual", CompletionItemState.Pending)] }, "obligations_pending", "acceptance-pending-zero-done"),
            (good with { DeploymentItems = [new("deploy", CompletionItemState.Pending)] }, "obligations_pending", "deployment-pending-zero-done"),
            (good with { DeploymentItems = [new("deploy", CompletionItemState.Satisfied, digest, good.LandedSha, "v1", new string('b',40), "v1")] }, "deployment_mismatch", "deploy-sha-mismatch-zero-done"),
            (good with { DeploymentItems = [new("deploy", CompletionItemState.Satisfied, digest, good.LandedSha, "v1", good.LandedSha, "v2")] }, "deployment_mismatch", "deploy-version-mismatch-zero-done"),
            (good with { Companion = good.Companion with { Required = true, CardId = Guid.NewGuid() } }, "companion_missing", "companion-missing-zero-done"),
            (good with { Companion = good.Companion with { ImplementationTaskId = w.ReviewId } }, "companion_mismatch", "companion-owner-refused"),
        })
        {
            await w.ReviseAsync(request);
            await w.RefusedAsync(await w.ProposeAsync(), reason, label);
        }
        await w.ReviseAsync(good with { AcceptanceItems = [new("manual", CompletionItemState.Satisfied, digest, Actor: "forged")],
            DeploymentItems = [new("deploy", CompletionItemState.Satisfied, digest, good.LandedSha, "v1", good.LandedSha, "v1")] });
        await using (var db = w.Db())
        {
            var latest = await db.CardCompletionAcceptances.Where(a => a.CardId == w.CardId).OrderByDescending(a => a.Revision).FirstAsync();
            JsonSerializer.Deserialize<CompletionItem[]>(latest.AcceptanceItemsJson)![0].Actor.ShouldBe("operator", "authenticated-actor-retained");
            latest.Revision.ShouldBe(9, "acceptance-appends-each-revision");
        }
        (await w.CloseAsync()).Disposition.ShouldBe("completed");
    }

    [Test]
    public async Task C1281_ConcurrentClose()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        var proposal = await w.ProposeAsync();
        await using (var db = w.Db())
        {
            foreach (var status in new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
            {
                var task = new AgentTask { Id = Guid.NewGuid(), CardId = w.CardId, Title = "new work", Goal = "new work", Status = status, Role = AgentTaskRole.Code };
                db.AgentTasks.Add(task); await db.SaveChangesAsync();
                await w.RefusedAsync(proposal, "open_task", "queued-implementation-not-canceled:" + status);
                (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(status);
                db.AgentTasks.Remove(task); await db.SaveChangesAsync();
            }
            var card = await db.Cards.SingleAsync(c => c.Id == w.CardId);
            card.ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync();
            await w.RefusedAsync(proposal, "card_ineligible", "archived-zero-done");
            card.ArchivedAt = null;
            foreach (var status in new[] { CardStatus.NeedsDecision, CardStatus.Done, CardStatus.Canceled })
            {
                card.Status = status; await db.SaveChangesAsync();
                (await Should.ThrowAsync<ConflictException>(() => w.CompleteAsync(proposal))).Code.ShouldBe("card_completion_card_ineligible", "terminal-or-decision-zero-new-move");
            }
            card.Status = CardStatus.Review;
            var session = new AgentSession { Id = Guid.NewGuid(), DefinitionName = "fixture", Cwd = w.Land.Fixture.Repository };
            db.AgentSessions.Add(session); card.OwnerSessionId = session.Id; await db.SaveChangesAsync();
            await w.RefusedAsync(proposal, "card_ineligible", "owned-zero-done");
            card.OwnerSessionId = null; await db.SaveChangesAsync();
        }
        await w.ReviseAsync(w.Request);
        await w.RefusedAsync(proposal, "acceptance_changed", "changed-acceptance-refused");
        proposal = await w.ProposeAsync();
        w.Settings.PublishedCloseDecisionRevision = "d2";
        await w.RefusedAsync(proposal, "policy_changed", "changed-policy-refused");
        w.Settings.PublishedCloseDecisionRevision = "d1";
        await using (var db = w.Db())
        {
            var card = await db.Cards.SingleAsync(c => c.Id == w.CardId);
            var done = await db.BoardColumns.SingleAsync(c => c.BoardId == card.BoardId && c.CardStatus == CardStatus.Done);
            await w.Cards(db).MoveAsync(card.Id, new(done.Id, card.ConcurrencyToken, "human wins after proposal"), default);
        }
        (await Should.ThrowAsync<ConflictException>(() => w.CompleteAsync(proposal))).Code.ShouldBe("card_completion_card_changed", "human-between-proposal-and-write-wins");
        await using var read = w.Db();
        (await read.CardCompletionReceipts.CountAsync(r => r.CardId == w.CardId)).ShouldBe(0);
        (await read.CardRevisions.CountAsync(r => r.CardId == w.CardId)).ShouldBe(1, "newer-human-zero-done");
    }

    [Test]
    public async Task C1281_ShadowGate()
    {
        await using var w = await World.CreateAsync(); await w.PrepareAsync();
        w.Settings.PublishedClose = PublishedCloseMode.Disabled;
        (await w.CloseAsync()).Disposition.ShouldBe("disabled", "disabled-zero-done");
        w.Settings.PublishedClose = PublishedCloseMode.Shadow;
        (await w.CloseAsync()).Disposition.ShouldBe("shadow", "shadow-zero-done");
        w.Settings.PublishedClose = PublishedCloseMode.Enabled;
        var last = w.Settings.PublishedCloseShadowObservations[^1];
        w.Settings.PublishedCloseShadowObservations.RemoveAt(29);
        await w.RefusedAsync(await w.ProposeAsync(), "shadow_unqualified", "under-30-refused");
        w.Settings.PublishedCloseShadowObservations.Add(last with { ExpectedClose = false });
        await w.RefusedAsync(await w.ProposeAsync(), "shadow_unqualified", "false-proposal-refused");
        w.Settings.PublishedCloseShadowObservations[29] = last with { AcceptanceId = Guid.NewGuid() };
        await w.RefusedAsync(await w.ProposeAsync(), "shadow_evidence_missing", "invented-shadow-evidence-refused");
        w.Settings.PublishedCloseShadowObservations[29] = last;
        (await w.CloseAsync()).Disposition.ShouldBe("completed", "qualified-control-closes");
    }

    [Test]
    public async Task C1281_CloseRecovery()
    {
        await using var w = await World.CreateAsync();
        await using (var seed = w.Db())
        {
            var agent = new Agent { Id = Guid.NewGuid(), Name = "assigned", Slug = "assigned", WorkingDirectory = w.Land.Fixture.Repository };
            seed.Agents.Add(agent);
            var card = await seed.Cards.SingleAsync(c => c.Id == w.CardId);
            card.AssignedAgentId = agent.Id; card.AgentQueuePosition = 1;
            await seed.SaveChangesAsync();
        }
        await w.PrepareAsync();
        var proposal = await w.ProposeAsync();
        foreach (var cut in new[] { "completion-after-move", "completion-after-dequeue", "completion-before-save", "completion-before-commit" })
        {
            w.Boundary.Cut = cut; w.Boundary.Triggered = false;
            await Should.ThrowAsync<InjectedFailure>(() => w.CompleteAsync(proposal));
            w.Boundary.Triggered.ShouldBeTrue(cut + "-reached");
            await using var db = w.Db();
            (await db.CardRevisions.CountAsync(r => r.CardId == w.CardId)).ShouldBe(0, "close-effects-atomic:" + cut);
            (await db.CardCompletionReceipts.CountAsync(r => r.CardId == w.CardId)).ShouldBe(0);
            var retained = await db.Cards.SingleAsync(c => c.Id == w.CardId);
            retained.Status.ShouldBe(CardStatus.Review);
            retained.AssignedAgentId.ShouldNotBeNull("dequeue-rolled-back:" + cut);
            retained.AgentQueuePosition.ShouldBe(1, "queue-position-rolled-back:" + cut);
        }
        w.Boundary.Cut = null;
        w.Events.Callback = async () =>
        {
            await using var db = w.Db();
            (await db.CardCompletionReceipts.CountAsync(r => r.CardId == w.CardId)).ShouldBe(1, "event-sees-committed-close");
            throw new InjectedFailure();
        };
        await Should.ThrowAsync<InjectedFailure>(() => w.CompleteAsync(proposal));
        w.Events.Callback = null;
        (await w.CompleteAsync(proposal)).Disposition.ShouldBe("already-completed");
        (await w.CompleteAsync(proposal)).Disposition.ShouldBe("already-completed");
        await using var read = w.Db();
        var receipt = await read.CardCompletionReceipts.SingleAsync(r => r.CardId == w.CardId);
        (await read.CardRevisions.SingleAsync(r => r.CardId == w.CardId)).Id.ShouldBe(receipt.MoveRevisionId, "same-operation-close-count == 1");
        var completed = await read.Cards.SingleAsync(c => c.Id == w.CardId);
        completed.AssignedAgentId.ShouldBeNull("dequeue-committed-with-receipt");
        completed.AgentQueuePosition.ShouldBeNull();
    }

    [Test]
    public async Task C1281_CleanupDebt()
    {
        await using var w = await World.CreateAsync(retainResidue: true); await w.PrepareAsync();
        var before = (await w.Land.OperationAsync()).ShouldNotBeNull();
        before.Cleanup.ShouldNotBe(LandCleanupStatus.Complete, "fixture-retains-cleanup-debt");
        var pushes = w.Land.Fixture.Git.Trace.Count(a => a[0] == "push");
        (await w.CloseAsync()).Disposition.ShouldBe("completed");
        var after = (await w.Land.OperationAsync()).ShouldNotBeNull();
        after.Cleanup.ShouldBe(before.Cleanup); after.Id.ShouldBe(before.Id);
        w.Land.Fixture.Git.Trace.Count(a => a[0] == "push").ShouldBe(pushes, "no-second-push");
        Directory.Exists(w.Land.Fixture.Source).ShouldBeTrue("cleanup-residue-retained");
    }

    [Test]
    public async Task C1294_UnlandedCodeSiblingBlocksClose()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        Guid siblingId;
        await using (var db = w.Db())
        {
            siblingId = Guid.NewGuid();
            var planId = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = siblingId, RootTaskId = siblingId, CardId = w.CardId, Title = "sibling code", Goal = "sibling code",
                Role = AgentTaskRole.Code, Status = AgentTaskStatus.Succeeded,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = planId, RootTaskId = planId, CardId = w.CardId, Title = "sibling plan", Goal = "sibling plan",
                Role = AgentTaskRole.Plan, Status = AgentTaskStatus.Succeeded,
            });
            await db.SaveChangesAsync();
        }
        var proposal = await w.ProposeAsync();
        await w.RefusedAsync(proposal, "unlanded_sibling", "succeeded-unlanded-code-sibling-blocks-done");
        await using (var db = w.Db())
        {
            var operation = await db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == w.Request.OperationId);
            var published = JsonSerializer.Deserialize<AgentTaskLanding>(JsonSerializer.Serialize(operation))!;
            published.Id = Guid.NewGuid();
            published.TaskId = siblingId;
            published.Active = false;
            published.RecoveryRefPrefix = $"refs/antiphon/land/{published.TaskId:N}/{published.Id:N}";
            db.AgentTaskLandings.Add(published);
            await db.SaveChangesAsync();
        }
        (await w.CompleteAsync(proposal)).Disposition.ShouldBe("completed", "published-code-sibling-allows-done");
        await using var read = w.Db();
        (await read.AgentTasks.SingleAsync(t => t.CardId == w.CardId && t.Role == AgentTaskRole.Plan)).Status
            .ShouldBe(AgentTaskStatus.Succeeded, "unlanded-plan-sibling-stays");
    }

    [Test]
    public async Task C1294_CloseCompletesWorkflowAndClearsActiveRun()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        var instant = DateTime.UtcNow;
        var stamp = new DateTime(instant.Ticks - instant.Ticks % 10, DateTimeKind.Utc);
        Guid runId;
        await using (var db = w.Db())
        {
            var definition = new PipelineDefinition
            {
                Id = Guid.NewGuid(), Name = "c1294-" + Guid.NewGuid().ToString("N"), Source = PipelineDefinitionSource.Custom,
                CreatedAt = stamp, UpdatedAt = stamp,
            };
            var revision = new PipelineDefinitionRevision
            {
                Id = Guid.NewGuid(), DefinitionId = definition.Id, RevisionNumber = 1, StagesJson = "[]",
                ContentHash = "c1294run", CreatedAt = stamp,
            };
            runId = Guid.NewGuid();
            db.AddRange(definition, revision, new CardWorkflowRun
            {
                Id = runId, CardId = w.CardId, PipelineDefinitionId = definition.Id,
                PipelineDefinitionRevisionId = revision.Id, WorkflowName = definition.Name,
                Status = CardWorkflowRunStatus.Running, CreatedAt = stamp, UpdatedAt = stamp,
            });
            var card = await db.Cards.SingleAsync(c => c.Id == w.CardId);
            card.ActiveWorkflowRunId = runId;
            await db.SaveChangesAsync();
            var stored = await db.CardWorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
            await w.ReviseAsync(w.Request with
            {
                WorkflowRunId = runId,
                PipelineDefinitionRevisionId = revision.Id,
                CurrentStageId = stored.CurrentStageId,
                WorkflowUpdatedAt = stored.UpdatedAt,
            });
        }
        (await w.CloseAsync()).Disposition.ShouldBe("completed", "active-workflow-run-closes");
        await using var read = w.Db();
        var run = await read.CardWorkflowRuns.SingleAsync(r => r.Id == runId);
        run.Status.ShouldBe(CardWorkflowRunStatus.Completed, "workflow-run-marked-completed");
        run.CompletedAt.ShouldNotBeNull("workflow-run-completed-at");
        (await read.Cards.SingleAsync(c => c.Id == w.CardId)).ActiveWorkflowRunId
            .ShouldBeNull("completed-run-is-not-the-active-run");
    }

    [Test]
    public async Task C1294_ShadowAdjudicatorMustDifferFromAcceptanceActor()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        var last = w.Settings.PublishedCloseShadowObservations[^1];
        w.Settings.PublishedCloseShadowObservations[^1] = last with { Adjudicator = "operator" };
        await w.RefusedAsync(await w.ProposeAsync(), "shadow_adjudicator_dependent", "acceptance-actor-cannot-adjudicate");
        w.Settings.PublishedCloseShadowObservations[^1] = last;
        (await w.CloseAsync()).Disposition.ShouldBe("completed", "independent-adjudicator-still-closes");
    }

    [Test]
    public async Task C1294_ClosePushesLinkedTrackerAndCapturesReviewCheckpoint()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        var agentId = Guid.NewGuid();
        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates =
            [
                new TrackedIssue("acme/app#1", "#1", "Title", "Body", "open", 0, [], [],
                    "https://github.test/acme/app/1", "{}"),
            ],
        };
        await using (var db = w.Db())
        {
            var now = DateTime.UtcNow;
            var board = await db.Boards.SingleAsync();
            board.TrackerKind = TrackerKind.GitHubIssues;
            board.TrackerActivatedAt = now;
            db.BoardWorkflowDefinitions.Add(new BoardWorkflowDefinition
            {
                Id = Guid.NewGuid(), BoardId = board.Id, Version = 1, Name = "Tracked", IsActive = true,
                CreatedAt = now, UpdatedAt = now,
                Content = """
                    ---
                    tracker:
                      kind: github_issues
                      repository: acme/app
                      active_states: [open]
                      sync_out_create: false
                    ---
                    Work.
                    """,
            });
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = "c1294-reviewer", Slug = "c1294-" + agentId.ToString("N")[..12],
                WorkingDirectory = w.Land.Fixture.Source,
            });
            var card = await db.Cards.SingleAsync(c => c.Id == w.CardId);
            card.AssignedAgentId = agentId;
            card.AgentQueuePosition = 1;
            db.ExternalIssueRefs.Add(new ExternalIssueRef
            {
                Id = Guid.NewGuid(), CardId = card.Id, TrackerKind = TrackerKind.GitHubIssues,
                ExternalId = "acme/app#1", ExternalKey = "#1", Url = "https://github.test/acme/app/1",
                RawPayloadJson = "{}", LastSyncedAt = now, Origin = ExternalIssueOrigin.ExternalImport,
                LastKnownExternalState = "open", LastRevisionSynced = 0,
            });
            await db.SaveChangesAsync();
        }
        (await w.CloseWithEvidenceAsync(fake)).Disposition.ShouldBe("completed", "linked-close-still-completes");
        await using var read = w.Db();
        var checkpoints = await read.AgentReviewCheckpoints.CountAsync(c => c.AgentId == agentId
            && c.Reason == "Card CARD-0001 completed");
        var pushes = fake.SetStateCalls.Count;
        var state = (await read.ExternalIssueRefs.SingleAsync(r => r.CardId == w.CardId)).LastKnownExternalState;
        (checkpoints == 1 && pushes == 1 && state == "closed").ShouldBeTrue(
            $"review-checkpoint-and-tracker-close checkpoints={checkpoints} pushes={pushes} state={state}");
    }

    [Test]
    public async Task C1294_ShadowCloseRecordsProposal()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        w.Settings.PublishedClose = PublishedCloseMode.Shadow;
        (await w.CloseAsync()).Disposition.ShouldBe("shadow", "shadow-close-does-not-complete");
        await using (var read = w.Db())
        {
            var rows = await read.CardCompletionShadowEvents.Where(e => e.CardId == w.CardId).ToListAsync();
            rows.Count.ShouldBe(1, "shadow-proposal-recorded");
            var row = rows[0];
            var acceptance = await read.CardCompletionAcceptances.SingleAsync(a => a.CardId == w.CardId);
            row.AcceptanceId.ShouldBe(acceptance.Id, "shadow-proposal-binds-the-acceptance");
            row.OperationId.ShouldBe(acceptance.OperationId!.Value, "shadow-proposal-binds-the-publication");
            row.ProposedClose.ShouldBeTrue("shadow-proposes-close");
            row.ExpectedClose.ShouldBeNull("shadow-proposal-is-unadjudicated");
            row.Adjudicator.ShouldBeNull("shadow-proposal-has-no-adjudicator");
            row.AdjudicatedAt.ShouldBeNull("shadow-proposal-has-no-adjudication-time");
            row.Actor.ShouldBe("operator", "shadow-proposal-records-the-authenticated-actor");
            row.RecordedAt.ShouldNotBe(default, "shadow-proposal-is-stamped");
            (await read.Cards.SingleAsync(c => c.Id == w.CardId)).Status.ShouldBe(CardStatus.Review, "shadow-leaves-the-card-in-review");
            (await read.CardCompletionReceipts.CountAsync(r => r.CardId == w.CardId)).ShouldBe(0, "shadow-writes-no-receipt");
            (await read.CardRevisions.CountAsync(r => r.CardId == w.CardId && r.Kind == CardRevisionKind.Move))
                .ShouldBe(0, "shadow-writes-no-done-move");
        }
        (await w.CloseAsync()).Disposition.ShouldBe("shadow", "second-shadow-close-is-idempotent");
        await using var again = w.Db();
        (await again.CardCompletionShadowEvents.CountAsync(e => e.CardId == w.CardId))
            .ShouldBe(1, "second-shadow-close-does-not-insert-again");
    }

    [Test]
    public async Task C1294_DurableCohortQualifiesWithoutSettings()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        w.Settings.PublishedCloseShadowObservations.Clear();
        await using (var db = w.Db())
        {
            var cohort = await db.CardCompletionAcceptances.AsNoTracking()
                .Where(a => a.CardId != w.CardId && a.OperationId != null).ToListAsync();
            cohort.Count.ShouldBe(30, "seeded-publication-events");
            foreach (var acceptance in cohort)
                db.CardCompletionShadowEvents.Add(new CardCompletionShadowEvent
                {
                    Id = Guid.NewGuid(), CardId = acceptance.CardId, AcceptanceId = acceptance.Id,
                    OperationId = acceptance.OperationId!.Value, ProposedClose = true, ExpectedClose = true,
                    Adjudicator = "independent-operator", AdjudicatedAt = acceptance.RecordedAt,
                    Actor = "operator", RecordedAt = acceptance.RecordedAt,
                });
            var own = await db.CardCompletionAcceptances.AsNoTracking().SingleAsync(a => a.CardId == w.CardId);
            db.CardCompletionShadowEvents.Add(new CardCompletionShadowEvent
            {
                Id = Guid.NewGuid(), CardId = w.CardId, AcceptanceId = own.Id,
                OperationId = own.OperationId!.Value, ProposedClose = true,
                Actor = "operator", RecordedAt = own.RecordedAt,
            });
            await db.SaveChangesAsync();
        }
        (await w.CloseAsync()).Disposition.ShouldBe("completed", "adjudicated-durable-cohort-enables-close");
    }

    [Test]
    public async Task C1294_DurableObservationMustAgreeWithSettings()
    {
        await using var w = await World.CreateAsync();
        await w.PrepareAsync();
        var last = w.Settings.PublishedCloseShadowObservations[^1];
        await using (var db = w.Db())
        {
            db.CardCompletionShadowEvents.Add(new CardCompletionShadowEvent
            {
                Id = Guid.NewGuid(), CardId = w.CardId, AcceptanceId = last.AcceptanceId,
                OperationId = last.OperationId, ProposedClose = last.ProposedClose, ExpectedClose = !last.ExpectedClose,
                Adjudicator = last.Adjudicator, AdjudicatedAt = last.AdjudicatedAt,
                Actor = "operator", RecordedAt = last.AdjudicatedAt,
            });
            await db.SaveChangesAsync();
        }
        await w.RefusedAsync(await w.ProposeAsync(), "shadow_unqualified", "durable-cohort-must-agree");
    }

    private sealed class InjectedFailure : Exception { }
    private sealed class Boundary : LandDeliveryBoundary
    {
        public string? Cut { get; set; }
        public bool Triggered { get; set; }
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary == Cut) { Triggered = true; throw new InjectedFailure(); }
            return Task.CompletedTask;
        }
    }
    private sealed class Events : IEventBus
    {
        public Func<Task>? Callback { get; set; }
        public Task PublishToAllAsync(string name, object payload, CancellationToken ct = default) => name == "CardChanged" && Callback is not null ? Callback() : Task.CompletedTask;
        public Task PublishToGroupAsync(string group, string name, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class World : IAsyncDisposable
    {
        public LandingSafetyHarness Land { get; } = new();
        public Guid CardId { get; } = Guid.NewGuid();
        public Guid ReviewId { get; } = Guid.NewGuid();
        public Guid EvidenceId { get; } = Guid.NewGuid();
        public string SourceSha { get; private set; } = "";
        public WriteCardCompletionAcceptanceRequest Request { get; set; } = null!;
        public CardWorkTransitionSettings Settings { get; } = new() { PublishedClose = PublishedCloseMode.Enabled,
            PublishedClosePolicyRevision = "p1", PublishedCloseDecisionRevision = "d1" };
        public Boundary Boundary { get; } = new();
        public Events Events { get; } = new();
        public AppDbContext Db() => Land.CreateContext();
        public CardService Cards(AppDbContext db, TrackerCardStatePushService? push = null,
            AgentReviewCheckpointService? checkpoints = null) =>
            new(new CardStore(db), new CardContextUsageReader(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfAdvisoryLocks(db),
                null!, null!, null!, Events, TimeProvider.System, checkpoints!, trackerStatePush: push);
        public async Task<CompletePublishedCardResult> CloseWithEvidenceAsync(FakeBidirectionalTracker tracker)
        {
            await using var db = Db();
            var push = new TrackerCardStatePushService(new TrackerCardStatePushStore(db), new EfUnitOfWork(db),
                new TrackerTokenResolver(new ApiKeyEnvironmentReader(db), new Antiphon.Tests.ApiKeys.FakeApiKeyProtector(),
                    NullLogger<TrackerTokenResolver>.Instance),
                [tracker], Options.Create(new TrackerSettings()), NullLogger<TrackerCardStatePushService>.Instance,
                TimeProvider.System);
            var checkpoints = new AgentReviewCheckpointService(new AgentReviewCheckpointStore(db), new EfUnitOfWork(db),
                new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance),
                NullLogger<AgentReviewCheckpointService>.Instance);
            return await Cards(db, push, checkpoints).CompletePublishedAsync(await Completion(db).ProposeAsync(CardId, default),
                Completion(db), "operator", default);
        }
        private PublishedCardCompletion Completion(AppDbContext db) => new(new PublishedCardCompletionStore(db),
            new CardCompletionAcceptanceStore(db), new EfRowLocks(db), new CardCompletionReviewEvidence(db), new EfUnitOfWork(db),
            Options.Create(Settings), Boundary, TimeProvider.System);
        public async Task<PublishedCardCompletionProposal> ProposeAsync()
        { await using var db = Db(); return await Completion(db).ProposeAsync(CardId, default); }
        public async Task<CompletePublishedCardResult> CompleteAsync(PublishedCardCompletionProposal proposal)
        { await using var db = Db(); return await Cards(db).CompletePublishedAsync(proposal, Completion(db), "operator", default); }
        public async Task<CompletePublishedCardResult> CloseAsync() => await CompleteAsync(await ProposeAsync());
        public async Task RefusedAsync(PublishedCardCompletionProposal proposal, string code, string label)
        {
            (await Should.ThrowAsync<ConflictException>(() => CompleteAsync(proposal))).Code.ShouldBe("card_completion_" + code, label);
            await using var db = Db();
            (await db.CardCompletionReceipts.CountAsync(r => r.CardId == CardId)).ShouldBe(0, label);
        }
        public async Task ReviseAsync(WriteCardCompletionAcceptanceRequest request)
        {
            await using var db = Db();
            var revision = await db.CardCompletionAcceptances.Where(a => a.CardId == CardId).MaxAsync(a => a.Revision);
            Request = request with { ExpectedRevision = revision };
            await WriteAsync();
        }
        public async Task PrepareAsync()
        {
            await WriteAsync();
            await using var db = Db();
            var template = await db.CardCompletionAcceptances.AsNoTracking().SingleAsync(a => a.CardId == CardId);
            var operation = await db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == template.OperationId);
            // Qualification predicate fixture: retained correlated event records, not live Q-4 credit.
            for (var i = 0; i < 30; i++)
            {
                var op = JsonSerializer.Deserialize<AgentTaskLanding>(JsonSerializer.Serialize(operation))!;
                op.Id = Guid.NewGuid(); op.Active = false;
                op.RecoveryRefPrefix = $"refs/antiphon/land/{op.TaskId:N}/{op.Id:N}";
                var a = JsonSerializer.Deserialize<CardCompletionAcceptance>(JsonSerializer.Serialize(template))!;
                a.Id = Guid.NewGuid(); a.CardId = Guid.NewGuid(); a.OperationId = op.Id;
                db.AgentTaskLandings.Add(op); db.CardCompletionAcceptances.Add(a);
                Settings.PublishedCloseShadowObservations.Add(new(a.Id, op.Id, true, true, "independent-operator", DateTime.UtcNow));
            }
            await db.SaveChangesAsync();
        }
        public static async Task<World> CreateAsync(bool publish = true, bool retainResidue = false)
        {
            var w = new World();
            await w.Land.InitializeAsync();
            w.SourceSha = await w.Land.AddSourceAsync();
            await using (var db = w.Db())
            {
                var project = new Project { Id = Guid.NewGuid(), Name = "completion", LocalRepositoryPath = w.Land.Fixture.Repository };
                var board = new Board { Id = Guid.NewGuid(), Name = "completion", ProjectId = project.Id };
                var review = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Review", StateKey = "review", CardStatus = CardStatus.Review };
                var done = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Done", StateKey = "done", CardStatus = CardStatus.Done, IsTerminal = true, ColumnOrder = 1 };
                var card = new Card { Id = w.CardId, BoardId = board.Id, BoardColumnId = review.Id, Identifier = "CARD-0001", Title = "completion", Status = CardStatus.Review };
                db.AddRange(project, board, review, done, card);
                var owner = await db.AgentTasks.SingleAsync(t => t.Id == w.Land.Fixture.TaskId);
                owner.CardId = w.CardId; owner.ProjectId = project.Id;
                db.AgentTasks.Add(new AgentTask { Id = w.ReviewId, RootTaskId = w.ReviewId, Title = "Review", Goal = "Review", Role = AgentTaskRole.Review,
                    Stage = OrchestrationStage.Review, Status = AgentTaskStatus.Succeeded, CardId = w.CardId, ProjectId = project.Id,
                    RepoPath = w.Land.Fixture.Repository, WorkingDirectory = w.Land.Fixture.Repository });
                db.StageOutcomes.Add(new StageOutcome { Id = w.EvidenceId, Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
                    Source = StageOutcomeSource.Delegate, StageTaskId = w.ReviewId, SubjectTaskId = owner.Id, CardId = w.CardId,
                    ReviewedSourceSha = w.SourceSha, ReviewedSourceRef = w.Land.Fixture.SourceRef, ReviewedRepositoryPath = w.Land.Fixture.Repository,
                    ReviewedSourceClean = true, VerificationProfileVersion = 1, CommissionedRound = VerificationRound.Final, OrdinaryScopeCompleted = VerificationScope.Full });
                await db.SaveChangesAsync();
                w.Request = new(0, card.ConcurrencyToken, null, null, null, null, owner.Id, w.Land.Fixture.Repository,
                    w.Land.Fixture.SourceRef, w.SourceSha, w.EvidenceId, null, null, "p1", "d1", [], [],
                    new("source-only", "No deployment or manual acceptance required"), new(false, null, owner.Id, null), true);
            }
            if (publish)
            {
                if (retainResidue)
                    w.Land.Fixture.Git.AfterCommand = async (_, args, result) =>
                    {
                        if (args[0] == "push" && result.Succeeded && args.Any(a => a.EndsWith(":" + w.Land.Fixture.TargetRef)))
                            await File.WriteAllTextAsync(Path.Combine(w.Land.Fixture.Source, "retained-after-publication.txt"), "valuable untracked residue\n");
                    };
                await w.Land.RequestAsync(expectedSourceSha: w.SourceSha, reviewEvidenceId: w.EvidenceId);
                await w.Land.RunQueuedAsync();
                w.Land.Fixture.Git.AfterCommand = null;
                var op = (await w.Land.OperationAsync()).ShouldNotBeNull();
                new AgentTaskLandingState().HasPublication(op).ShouldBeTrue("real-private-publication");
                var observed = await w.Land.Fixture.RequiredAsync(w.Land.Fixture.Observer, "fetch", "origin", w.Land.Fixture.TargetRef);
                (await w.Land.Fixture.RequiredAsync(w.Land.Fixture.Observer, "rev-parse", "FETCH_HEAD")).Trim().ShouldBe(op.VerifiedSourceSha);
                w.Request = w.Request with { OperationId = op.Id, LandedSha = op.VerifiedSourceSha,
                    Companion = w.Request.Companion with { OperationId = op.Id } };
            }
            return w;
        }
        public async Task WriteAsync()
        {
            await using var db = Db();
            var service = new CardCompletionAcceptanceService(new CardCompletionAcceptanceStore(db),
                new EfUnitOfWork(db), new EfRowLocks(db), new CardCompletionReviewEvidence(db), TimeProvider.System);
            await service.WriteAsync(CardId, Request, "operator", default);
        }
        public ValueTask DisposeAsync() => Land.DisposeAsync();
    }
}
