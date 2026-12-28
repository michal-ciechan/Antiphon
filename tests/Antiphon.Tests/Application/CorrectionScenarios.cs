using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>Two scenarios of the correction endpoint. AdvisoryChangePolicyTests runs them, and the pipeline speed tests run them again before their own part.</summary>
internal static class CorrectionScenarios
{
    internal static async Task ReceiptCorrectionAsync()
    {
        await using var w = await CorrectionWorld.CreateAsync();
        var first = await w.PostAsync(w.Request);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, "valid-correction-route");
        var receipt = (await first.Content.ReadFromJsonAsync<ReviewEvidenceCorrectionResponse>()).ShouldNotBeNull();
        receipt.Disposition.ShouldBe("corrected");
        Directory.Delete(w.ProducerRoot, true);
        await w.RestartAsync();
        using var repeat = await w.PostAsync(w.Request);
        repeat.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await repeat.Content.ReadFromJsonAsync<ReviewEvidenceCorrectionResponse>())!.CorrectionId.ShouldBe(receipt.CorrectionId);
        await using var db = w.Db();
        (await db.ReviewEvidenceCorrections.CountAsync()).ShouldBe(1, "one-audited-correction");
        (await db.AgentTaskEvents.CountAsync()).ShouldBe(1, "one-audit");
        (await db.AgentTasks.CountAsync(t => t.Role == AgentTaskRole.Review)).ShouldBe(1, "zero-new-reviews");
        var old = await db.StageOutcomes.AsNoTracking().SingleAsync(o => o.Id == w.Request.PredecessorEvidenceId);
        old.Outcome.ShouldBe(StageOutcomeKind.Found, "historical-row-unchanged");
        old.CostUsd.ShouldBe(12.34m);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == w.Review.Id)).Result.ShouldBe(w.Review.Result);
        var subject = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == w.Request.SubjectTaskId);
        (await LandApproval.LoadUsableEvidenceAsync(new LandApprovalStore(db), receipt.SuccessorEvidenceId!.Value, w.Request.SourceSha,
            subject, CancellationToken.None)).Id.ShouldBe(receipt.SuccessorEvidenceId.Value, "actual-landing-consumer");
        foreach (var (request, label, code) in new[] {
            (w.Request with { SubjectTaskId = Guid.NewGuid() }, "foreign-subject-refused", "review_ineligible"),
            (w.Request with { SourceSha = new string('a', 40) }, "foreign-sha-refused", "assessment_coordinates_mismatch"),
            (w.Request with { SourceRef = "refs/heads/foreign" }, "foreign-ref-refused", "assessment_coordinates_mismatch"),
            (w.Request with { RepositoryPath = w.Request.RepositoryPath + "-sibling" }, "foreign-repository-refused", "review_ineligible") })
        {
            using var denied = await w.PostAsync(request);
            denied.StatusCode.ShouldBe(HttpStatusCode.Conflict, label);
            using var problem = JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("code").GetString().ShouldBe("review_evidence_correction_" + code, label);
        }
        (await db.ReviewEvidenceCorrections.CountAsync()).ShouldBe(1);
        var successor = await db.StageOutcomes.SingleAsync(o => o.Id == receipt.SuccessorEvidenceId);
        successor.Ref = "broken-link";
        await db.SaveChangesAsync();
        var broken = await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(() =>
            LandApproval.LoadUsableEvidenceAsync(new LandApprovalStore(db), successor.Id, w.Request.SourceSha, subject, CancellationToken.None));
        broken.Code.ShouldBe("review_evidence_correction_link_mismatch");
    }

    internal static async Task IncompleteNeverCleanAsync()
    {
        await using var w = await CorrectionWorld.CreateAsync();
        // The control must reach the actual route before any refusal can count as evidence.
        using var missing = await w.PostAsync(w.Request with { BundleDigest = new string('0', 64) });
        missing.StatusCode.ShouldBe(HttpStatusCode.OK, "missing-execution-route-reached");
        var absent = (await missing.Content.ReadFromJsonAsync<ReviewEvidenceCorrectionResponse>()).ShouldNotBeNull();
        absent.Disposition.ShouldBe("incomplete", "missing-run-no-approval");
        absent.MissingRows.ShouldBe(w.Request.Selection.Rows, "missing-selection-exact");
        await using (var db = w.Db()) (await db.StageOutcomes.CountAsync()).ShouldBe(1);
        foreach (var behavior in new[] { "Substantive", "Unknown", "Legacy" })
        {
            await w.BehaviorAsync(behavior);
            using var denied = await w.PostAsync(w.Request);
            denied.StatusCode.ShouldBe(HttpStatusCode.Conflict, "missing-behavior-substantive");
            using var problem = JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("code").GetString().ShouldBe("review_evidence_correction_behavior_requires_review");
        }
        await w.BehaviorAsync("Satisfied");
        using var valid = await w.PostAsync(w.Request);
        valid.StatusCode.ShouldBe(HttpStatusCode.OK, "restored-valid-control");
        foreach (var defect in new[] { "failed-row", "missing-trx", "missing-provenance", "wrong-receipt", "bad-number" })
        {
            await using var invalid = await CorrectionWorld.CreateAsync(defect);
            using var response = await invalid.PostAsync(invalid.Request);
            if (defect is "wrong-receipt" or "bad-number")
            {
                response.StatusCode.ShouldBe(HttpStatusCode.Conflict, defect);
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                problem.RootElement.GetProperty("code").GetString().ShouldBe("review_evidence_correction_" +
                    (defect == "bad-number" ? "receipt_invalid" : "receipt_coordinates_mismatch"));
            }
            else
            {
                response.StatusCode.ShouldBe(HttpStatusCode.OK, defect);
                var incomplete = (await response.Content.ReadFromJsonAsync<ReviewEvidenceCorrectionResponse>()).ShouldNotBeNull();
                incomplete.Disposition.ShouldBe("incomplete", defect + "-no-approval");
                incomplete.MissingRows.ShouldBe(defect == "missing-provenance" ? invalid.Request.Selection.Rows : ["CP-15"], defect + "-exact-selection");
            }
            await using var fresh = invalid.Db();
            (await fresh.ReviewEvidenceCorrections.CountAsync()).ShouldBe(0, defect + "-no-correction");
            (await fresh.StageOutcomes.CountAsync()).ShouldBe(1, defect + "-no-approval");
        }
    }
}
