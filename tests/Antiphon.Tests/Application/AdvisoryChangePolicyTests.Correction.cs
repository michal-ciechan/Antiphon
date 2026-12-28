using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Server.Infrastructure.Verification;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AdvisoryReviewRows;

namespace Antiphon.Tests.Application;

public partial class AdvisoryChangePolicyTests
{
    [Test]
    [Arguments("missing-blob")]
    [Arguments("missing-bundle")]
    [Arguments("changed-blob")]
    public async Task C1303_R12_LandRefusesUnavailableCorrectedEvidence(string defect)
    {
        await using var w = await CorrectionWorld.CreateAsync();
        using var corrected = await w.PostAsync(w.Request);
        corrected.StatusCode.ShouldBe(HttpStatusCode.OK);
        var receipt = (await corrected.Content.ReadFromJsonAsync<ReviewEvidenceCorrectionResponse>()).ShouldNotBeNull();
        receipt.Disposition.ShouldBe("corrected");
        var evidenceId = receipt.SuccessorEvidenceId.ShouldNotBeNull();
        string inventoryPath;
        await using (var db = w.Db())
        {
            inventoryPath = (await db.ReviewEvidenceCorrections.SingleAsync()).ImportedEvidenceIdentity;
            var subject = await db.AgentTasks.SingleAsync(t => t.Id == w.Request.SubjectTaskId);
            (await LandApproval.LoadUsableEvidenceAsync(new LandApprovalStore(db), evidenceId, w.Request.SourceSha,
                subject, CancellationToken.None)).Id.ShouldBe(evidenceId, "intact correction approves this source");
        }
        using var inventory = JsonDocument.Parse(await File.ReadAllTextAsync(inventoryPath));
        var relative = inventory.RootElement.GetProperty("files")[0].GetProperty("relativePath").GetString()!;
        var missingPath = defect == "missing-bundle" ? inventoryPath
            : Path.Combine(Path.GetDirectoryName(inventoryPath)!, relative);
        var original = await File.ReadAllBytesAsync(missingPath);
        if (defect == "changed-blob") await File.AppendAllTextAsync(missingPath, "changed retained bytes");
        else File.Delete(missingPath);

        var queue = new AgentTaskLandQueue();
        await using (var db = w.Db())
        {
            var error = await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(() =>
                Land(db, queue).RequestAsync(w.Request.SubjectTaskId,
                    new LandAgentTaskRequest(ExpectedSourceSha: w.Request.SourceSha, ReviewEvidenceId: evidenceId),
                    CancellationToken.None));
            error.StatusCode.ShouldBe(409);
            error.Code.ShouldBe("review_evidence_correction_retained_evidence_unavailable");
            error.Message.ShouldContain("Retained checkpoint bundle");
            error.Message.ShouldContain(w.Request.BundleDigest);
            error.Message.ShouldContain(inventoryPath);
            error.Message.ShouldContain("missing, unreadable, or changed");
            error.Message.ShouldContain("CheckpointReceipts:StorageRoot");
            error.Message.ShouldContain("Restore the original bundle");
            error.Message.ShouldContain("retry land");
            error.Message.ShouldContain("commission a new Review");
        }
        await using (var fresh = w.Db())
        {
            (await fresh.AgentTaskLandRequests.CountAsync()).ShouldBe(0, "refusal persists no landing request");
            var subject = await fresh.AgentTasks.SingleAsync(t => t.Id == w.Request.SubjectTaskId);
            subject.LandRequestedAt.ShouldBeNull();
            subject.CurrentLandRequestId.ShouldBeNull();
            (await fresh.StageOutcomes.CountAsync()).ShouldBe(2, "historical and corrected outcomes survive refusal");
        }
        queue.PendingCount.ShouldBe(0, "unverifiable evidence cannot enqueue publication");

        await File.WriteAllBytesAsync(missingPath, original);
        await using var restored = w.Db();
        var accepted = await Land(restored, queue).RequestAsync(w.Request.SubjectTaskId,
            new LandAgentTaskRequest(ExpectedSourceSha: w.Request.SourceSha, ReviewEvidenceId: evidenceId),
            CancellationToken.None);
        accepted.Status.ShouldBe("queued", "restoring the exact bundle permits retry");
        (await restored.AgentTaskLandRequests.SingleAsync()).ReviewEvidenceId.ShouldBe(evidenceId);
        queue.PendingCount.ShouldBe(1);
    }

    [Test]
    public Task C1281_ReceiptCorrection() => CorrectionScenarios.ReceiptCorrectionAsync();

    [Test]
    public Task C1281_IncompleteNeverClean() => CorrectionScenarios.IncompleteNeverCleanAsync();

    [Test]
    public async Task C1425_ProducerPackFixtureIsDeterministic()
    {
        var roots = new[] { "a", "b" }.Select(n => Path.Combine(Path.GetTempPath(), $"c1425-pack-{n}-" + Guid.NewGuid().ToString("N"))).ToArray();
        try
        {
            var packs = new List<C1281ProducerPackFixture.Pack>();
            foreach (var root in roots) { Directory.CreateDirectory(root); packs.Add(await C1281ProducerPackFixture.WriteAsync(root)); }
            var indexes = await Task.WhenAll(packs.Select(p => File.ReadAllBytesAsync(Path.Combine(p.ProducerRoot, "producer-pack-index.json"))));
            indexes[1].ShouldBe(indexes[0], "byte-identical-inventory");
            C1281ProducerPackFixture.Sha256(indexes[0]).ShouldBe(C1281ProducerPackFixture.InventoryDigest, "pinned-fixture-inventory");
            Encoding.UTF8.GetString(indexes[0]).ShouldBe(packs[0].InventoryJson);
            foreach (var pack in packs)
            {
                var head = await ScratchGitRepo.GitInAsync(pack.SelectionRepository, "rev-parse", "HEAD");
                head.Ok.ShouldBeTrue(head.StdErr);
                head.StdOut.Trim().ShouldBe(pack.SourceCommit, "selection-commit-is-inventory-source");
            }
            packs[1].SourceCommit.ShouldBe(packs[0].SourceCommit, "identical-selection-commit");
            using var inventory = JsonDocument.Parse(indexes[0]);
            inventory.RootElement.GetProperty("sourceCommit").GetString().ShouldBe(packs[0].SourceCommit);
            foreach (var entry in inventory.RootElement.GetProperty("files").EnumerateArray())
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(packs[0].ProducerRoot, entry.GetProperty("relativePath").GetString()!));
                bytes.LongLength.ShouldBe(entry.GetProperty("bytes").GetInt64());
                C1281ProducerPackFixture.Sha256(bytes).ShouldBe(entry.GetProperty("sha256").GetString(), "inventory-entry-digest");
            }
        }
        finally { foreach (var root in roots) GitFixtureCleanup.Delete(root); }
    }
}
