using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #190: after the migration a finding event keeps a reply's classification, the learn signals table exists with its
/// indexes, both round-trip through AppDbContext, and a run's signals go with it.
/// </summary>
[Category("Integration")]
public sealed class ReviewLearnSignalSchemaTests
{
    [Test]
    public async Task Migrated_reply_classifications_and_learn_signals_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207124450_AddReviewLearnSignals");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewLearnSignals'
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe([
            "ActorLogin:character varying:NO", "Chain:character varying:YES", "CheckId:character varying:YES", "Classifier:character varying:NO",
            "Confidence:double precision:YES", "CorrectsSignalId:uuid:YES", "CreatedAt:timestamp with time zone:NO", "FindingEventId:uuid:YES",
            "FindingId:uuid:NO", "FindingKey:character varying:NO", "Id:uuid:NO", "Instruction:character varying:YES", "JudgementJson:jsonb:YES",
            "Kind:character varying:NO",
            "Model:character varying:YES", "ModelOutcome:character varying:YES", "Option:character varying:YES",
            "OptionSet:character varying:YES", "Outcome:character varying:NO", "PrNumber:integer:YES", "Provider:character varying:YES",
            "Repo:character varying:NO", "RunId:uuid:NO", "Scope:character varying:YES", "ScopePath:character varying:YES",
            "SourceCommentId:character varying:YES", "SourceUrl:character varying:YES", "StandingInstruction:boolean:NO",
        ]);
        var eventColumns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewFindingEvents'
              AND column_name IN ('Intent', 'IntentConfidence', 'IntentSource', 'StandingInstruction', 'Instruction', 'InstructionScope', 'InstructionPath',
                'IntentJudgementJson', 'IntentOption', 'IntentOptionSet')
            ORDER BY column_name
            """).ToListAsync();
        eventColumns.ShouldBe([
            "Instruction:character varying:YES", "InstructionPath:character varying:YES", "InstructionScope:character varying:YES",
            "Intent:character varying:YES", "IntentConfidence:double precision:YES", "IntentJudgementJson:jsonb:YES",
            "IntentOption:character varying:YES", "IntentOptionSet:character varying:YES", "IntentSource:character varying:YES",
            "StandingInstruction:boolean:NO",
        ]);
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewLearnSignals' ORDER BY indexname
            """).ToListAsync();
        indexes.ShouldBe([
            "IX_ReviewLearnSignals_FindingId_CreatedAt", "IX_ReviewLearnSignals_Repo_CreatedAt", "IX_ReviewLearnSignals_RunId", "PK_ReviewLearnSignals",
        ]);

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 42, CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", CheckId = "SEED-0001", CreatedAt = now, UpdatedAt = now };
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Reply, ActorLogin = "dana", Text = "Only with a reason.",
            CreatedAt = now, Intent = ReviewReplyIntent.WrongDirection, IntentConfidence = 0.86, IntentSource = "model", StandingInstruction = true,
            Instruction = "Only add the label with a reason.", InstructionScope = ReviewInstructionScope.Path, InstructionPath = "deploy/**",
            IntentOption = "other_way", IntentOptionSet = "3f9c2a71be04", IntentJudgementJson = """{"decidedBy": "judge"}""",
        };
        db.ReviewRuns.Add(run);
        db.ReviewFindings.Add(finding);
        db.ReviewFindingEvents.Add(evt);
        var classified = new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), Kind = "reply-intent", RunId = run.Id, FindingId = finding.Id, FindingEventId = evt.Id, FindingKey = "F1",
            Repo = "acme/widgets", PrNumber = 42, CheckId = "SEED-0001", Outcome = ReviewReplyIntent.WrongDirection, StandingInstruction = true,
            Confidence = 0.86, Instruction = "Only add the label with a reason.", Scope = ReviewInstructionScope.Repo, SourceCommentId = "801",
            SourceUrl = "https://github.example/acme/widgets/pull/42#discussion_r801", ActorLogin = "dana", Classifier = "model",
            Chain = "decisions-default", Provider = "jev", Model = "jev-1", CreatedAt = now,
            Option = "other_way", OptionSet = "3f9c2a71be04", JudgementJson = """{"decidedBy": "judge"}""",
        };
        db.ReviewLearnSignals.Add(classified);
        db.ReviewLearnSignals.Add(new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), Kind = "reply-intent-correction", RunId = run.Id, FindingId = finding.Id, FindingEventId = evt.Id, FindingKey = "F1",
            Repo = "acme/widgets", Outcome = ReviewReplyIntent.StandingInstruction, StandingInstruction = true, ActorLogin = "erin",
            Classifier = "user", CorrectsSignalId = classified.Id, CreatedAt = now.AddMinutes(1),
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var storedEvent = await db.ReviewFindingEvents.SingleAsync(e => e.Id == evt.Id);
        (storedEvent.Intent, storedEvent.IntentConfidence, storedEvent.IntentSource, storedEvent.StandingInstruction, storedEvent.InstructionScope,
            storedEvent.InstructionPath).ShouldBe((ReviewReplyIntent.WrongDirection, (double?)0.86, "model", true,
            (ReviewInstructionScope?)ReviewInstructionScope.Path, "deploy/**"));
        var signals = await db.ReviewLearnSignals.Where(s => s.Repo == "acme/widgets").OrderBy(s => s.CreatedAt).ToListAsync();
        signals.Select(s => (s.Kind, s.Outcome, s.Classifier, s.Scope)).ShouldBe([
            ("reply-intent", ReviewReplyIntent.WrongDirection, "model", (ReviewInstructionScope?)ReviewInstructionScope.Repo),
            ("reply-intent-correction", ReviewReplyIntent.StandingInstruction, "user", (ReviewInstructionScope?)null),
        ]);
        (storedEvent.IntentOption, storedEvent.IntentOptionSet, storedEvent.IntentJudgementJson).ShouldBe(("other_way", "3f9c2a71be04", """{"decidedBy": "judge"}"""));
        (signals[0].Option, signals[0].OptionSet, signals[0].JudgementJson).ShouldBe(("other_way", "3f9c2a71be04", """{"decidedBy": "judge"}"""));
        signals[1].CorrectsSignalId.ShouldBe(classified.Id);
        (signals[0].Confidence, signals[0].Provider, signals[0].SourceCommentId).ShouldBe(((double?)0.86, "jev", "801"));

        db.ReviewRuns.Remove(await db.ReviewRuns.SingleAsync(r => r.Id == run.Id));
        await db.SaveChangesAsync();
        (await db.ReviewLearnSignals.CountAsync(s => s.RunId == run.Id)).ShouldBe(0, "a run's learn signals go with it");
    }
}
