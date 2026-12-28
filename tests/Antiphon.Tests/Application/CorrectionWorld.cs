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

namespace Antiphon.Tests.Application;

/// <summary>A Review whose retained evidence is attached through the correction endpoint and the validate verb of the checkpoint tool.</summary>
internal sealed class CorrectionWorld : IAsyncDisposable
{
    private IsolatedTestSchema _schema = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _operatorPath = "";
    public string Root { get; private set; } = "";
    public string ProducerRoot { get; private set; } = "";
    public string Repository { get; private set; } = "";
    public string SelectionRepository { get; private set; } = "";
    public AgentTask Review { get; private set; } = null!;
    public ReviewEvidenceCorrectionRequest Request { get; private set; } = null!;
    public WebApplication App => _app;
    public Action<IServiceCollection>? Configure { get; set; }
    public string ConnectionString => _schema.ConnectionString;
    public AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
    public static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static async Task<CorrectionWorld> CreateAsync(string? defect = null, Action<IServiceCollection>? configure = null)
    {
        var git = new LandingGit();
        var w = new CorrectionWorld { _schema = await TestDbFixture.CreateIsolatedSchemaAsync(),
            Root = Path.Combine(Path.GetTempPath(), "c1281-correction-" + Guid.NewGuid().ToString("N")) };
        Directory.CreateDirectory(w.Root);
        w.Configure = configure;
        w.Repository = DockerStackDocuments.RepoRoot;
        // CARD-1425: a deterministic in-test producer pack that owns its selection commit, so
        // these tests run on every clone. The positive is the unedited fixture; negative arms
        // edit only this private copy, never production code.
        var pack = await C1281ProducerPackFixture.WriteAsync(w.Root);
        w.ProducerRoot = pack.ProducerRoot;
        w.SelectionRepository = pack.SelectionRepository;
        var inventory = pack.InventoryJson;
        Digest(inventory).ShouldBe(C1281ProducerPackFixture.InventoryDigest, "pinned-fixture-inventory");
        var node = JsonNode.Parse(inventory)!;
        if (defect is not null)
        {
            var run = node["cleanCheckpointRun"]!.GetValue<string>();
            var reportRelative = $".antiphon/checkpoints/{run}/report.json";
            if (defect is "failed-row" or "wrong-receipt" or "bad-number")
            {
                var path = Path.Combine(w.ProducerRoot, reportRelative);
                var report = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
                if (defect == "bad-number") report["schemaVersion"] = 2.5;
                else if (defect == "wrong-receipt") report["commit"] = new string('a', 40);
                else report["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == "CP-15")!["state"] = "red";
                var content = report.ToJsonString();
                await File.WriteAllTextAsync(path, content);
                var entry = node["files"]!.AsArray().Single(e => e!["relativePath"]!.GetValue<string>() == reportRelative)!;
                entry["bytes"] = Encoding.UTF8.GetByteCount(content); entry["sha256"] = Digest(content);
            }
            else
            {
                var entry = node["files"]!.AsArray().Single(e => defect == "missing-trx"
                    ? e!["relativePath"]!.GetValue<string>() == $".antiphon/checkpoints/{run}/rows/CP-15/run.trx"
                    : e!["relativePath"]!.GetValue<string>().EndsWith("bin-c1281-foundation/checkpoint-build-source.json"));
                File.Delete(Path.Combine(w.ProducerRoot, entry!["relativePath"]!.GetValue<string>()));
                node["files"]!.AsArray().Remove(entry);
            }
            inventory = node.ToJsonString();
            await File.WriteAllTextAsync(Path.Combine(w.ProducerRoot, "producer-pack-index.json"), inventory);
        }
        using var index = JsonDocument.Parse(inventory);
        var source = index.RootElement.GetProperty("sourceCommit").GetString()!;
        var worktree = index.RootElement.GetProperty("sourceWorktree").GetString()!;
        var selectionPath = C1281ProducerPackFixture.SelectionPath;
        var plan = await git.RunAsync(w.SelectionRepository, ["show", source + ":" + selectionPath], CancellationToken.None);
        plan.Succeeded.ShouldBeTrue();
        var selection = new ReviewCorrectionSelection(selectionPath, source, C1281ProducerPackFixture.SelectionSection,
            Digest(plan.Output), ["CP-14", "CP-15", "CP-16"]);
        var subject = AdvisoryReviewRows.TaskRow(worktree, worktree, "feat/card-task-04228bff", AgentTaskRole.Code);
        w.Review = AdvisoryReviewRows.TaskRow(w.Root, worktree, "feat/review-fixture", AgentTaskRole.Review);
        w.Review.Stage = OrchestrationStage.Review;
        w.Review.FollowUpOfTaskId = subject.Id;
        w.Review.VerificationProfileVersion = 1;
        w.Review.VerificationRound = VerificationRound.Final;
        w.Review.Goal = "Review this component.\n--- correction selection v1 ---\n" + JsonSerializer.Serialize(selection);
        var old = AdvisoryReviewRows.ReviewRow(subject, source, StageOutcomeKind.Found);
        old.StageTaskId = w.Review.Id; old.ReviewedSourceRef = "refs/heads/" + subject.WorktreeBranch;
        old.ReviewedSourceClean = false; old.OrdinaryScopeCompleted = VerificationScope.None;
        old.CostUsd = 12.34m;
        w.Request = new(old.Id, "", subject.Id, source, old.ReviewedSourceRef!, worktree,
            selection, index.RootElement.GetProperty("task").GetString()!, Digest(inventory), "attach retained execution");
        await using (var db = w.Db()) { db.AgentTasks.AddRange(subject, w.Review); db.StageOutcomes.Add(old); await db.SaveChangesAsync(); }
        await w.BehaviorAsync("Satisfied");
        w._operatorPath = Path.Combine(w.Root, "operator-token");
        await w.RestartAsync();
        return w;
    }

    public async Task BehaviorAsync(string behavior)
    {
        Review.Result = "Retained typed assessment.\n--- correction assessment v1 ---\n" +
            JsonSerializer.Serialize(new { Behavior = behavior, SubjectTaskId = Request.SubjectTaskId,
                SourceSha = Request.SourceSha, SourceRef = Request.SourceRef, RepositoryPath = Request.RepositoryPath });
        if (behavior == "Legacy") Review.Result = "Historical unclassified Found report.";
        Request = Request with { ExpectedReportDigest = Digest(Review.Result) };
        await using var db = Db();
        (await db.AgentTasks.SingleAsync(t => t.Id == Review.Id)).Result = Review.Result;
        await db.SaveChangesAsync();
    }

    public async Task RestartAsync()
    {
        if (_app is not null) { _client.Dispose(); await _app.DisposeAsync(); }
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(_schema.ConnectionString));
        builder.Services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings { OperatorTokenPath = _operatorPath }));
        ConfigureCorrectionServices(builder.Services);
        Configure?.Invoke(builder.Services);
        _app = builder.Build();
        _app.UseMiddleware<ExceptionMiddleware>();
        _app.MapReviewEvidenceCorrectionEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Add(OperatorTokenFile.Header, OperatorTokenFile.ReadOrCreate(_operatorPath));
    }
    private void ConfigureCorrectionServices(IServiceCollection services)
    {
        services.AddSingleton<ILandingGit, LandingGit>();
        services.AddSingleton(Options.Create(new CheckpointReceiptSettings {
            StorageRoot = Path.Combine(Root, "retained"),
            // The validate verb of the checkpoint tool this test references, run with dotnet exec (no PowerShell).
            ValidatorScript = typeof(Antiphon.Checkpoints.Program).Assembly.Location,
            Producers = [new(Request.ProducerIdentity, Path.Combine(ProducerRoot, "producer-pack-index.json"),
                Request.BundleDigest, Request.RepositoryPath, SelectionRepository)] }));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<LandDeliveryBoundary>();
        services.AddScoped<ICheckpointReceiptValidator, CheckpointReceiptValidator>();
        services.AddScoped<IReviewEvidenceCorrectionStore, ReviewEvidenceCorrectionStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IRowLocks, EfRowLocks>();
        services.AddScoped<ICardCompletionReviewEvidence, Antiphon.Server.Composition.CardCompletionReviewEvidence>();
        services.AddScoped<ReviewEvidenceCorrectionService>();
    }
    public Task<HttpResponseMessage> PostAsync(ReviewEvidenceCorrectionRequest request) =>
        _client.PostAsJsonAsync($"/api/agent-tasks/{Review.Id:D}/review-evidence/corrections", request);
    public async ValueTask DisposeAsync()
    {
        _client?.Dispose(); if (_app is not null) await _app.DisposeAsync();
        await _schema.DisposeAsync(); GitFixtureCleanup.Delete(Root);
    }
}

/// <summary>The task and the outcome of an advisory follow-up.</summary>
internal static class AdvisoryReviewRows
{
    internal static AgentTask TaskRow(string path, string repo, string branch, AgentTaskRole role)
    {
        var id = Guid.NewGuid();
        return new() { Id = id, RootTaskId = id, Title = "Advisory follow-up", Goal = "Narrative only",
            Kind = AgentTaskKind.Worker, Role = role, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = path, RepoPath = repo, WorktreePath = path, WorktreeBranch = branch,
            Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow };
    }

    internal static StageOutcome ReviewRow(AgentTask owner, string sha, StageOutcomeKind outcome) => new() {
        Id = Guid.NewGuid(), SubjectTaskId = owner.Id, StageTaskId = Guid.NewGuid(), Stage = OrchestrationStage.Review,
        Source = StageOutcomeSource.Delegate, Outcome = outcome, ReviewedSourceSha = sha, ReviewedSourceClean = true,
        ReviewedSourceRef = owner.WorktreeBranch, ReviewedRepositoryPath = owner.RepoPath,
        CommissionedRound = VerificationRound.Final, OrdinaryScopeCompleted = VerificationScope.Full, RecordedAt = DateTime.UtcNow };
}
