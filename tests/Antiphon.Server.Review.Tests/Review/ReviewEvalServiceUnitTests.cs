using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewEvalService"/> over an in-memory <see cref="IReviewEvalScoreStore"/> (CARD-1729 Phase 9): an import reads
/// the run and its findings through the store and writes the case; a missing run reads no findings; on a host without the
/// eval store an eval is found by its runs' first-iteration triggers, and an eval with none is not found.
/// Phase9ReviewEvalScoreStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ReviewEvalServiceUnitTests
{
    [Test]
    public async Task An_import_reads_the_run_and_its_findings_through_the_store_and_writes_the_case()
    {
        var root = Directory.CreateTempSubdirectory("c1729-eval-");
        try
        {
            var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "org/repo", PrNumber = 7 };
            var run = new ReviewRun { Id = Guid.NewGuid(), Subject = subject };
            var store = new FakeStore { Run = run };
            store.Findings.Add(new ReviewEvalImportFindingRow { FilePath = "src/a.cs", LineStart = 10, Severity = ReviewSeverity.Major, Status = ReviewFindingStatus.Fixed });
            store.Findings.Add(new ReviewEvalImportFindingRow { FilePath = "src/b.cs", LineStart = 3, Severity = ReviewSeverity.Minor, Status = ReviewFindingStatus.Dismissed });

            var imported = await Service(store, root.FullName).ImportRunAsync("core", new ReviewEvalImportRequest(run.Id, "first"), default);

            (imported.MustFind, imported.MustNotPost).ShouldBe((1, 1));
            store.Calls.ShouldBe([$"import {run.Id}", $"findings {run.Id}"]);
            File.Exists(Path.Combine(root.FullName, "core", "first.yaml")).ShouldBeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task A_missing_run_reads_no_findings_and_an_eval_with_no_runs_is_not_found()
    {
        var store = new FakeStore();
        var service = Service(store, Path.GetTempPath());
        var missing = Guid.NewGuid();

        await Should.ThrowAsync<NotFoundException>(() => service.ImportRunAsync("core", new ReviewEvalImportRequest(missing, "x"), default));
        await Should.ThrowAsync<NotFoundException>(() => service.ScoreAsync("e1", null, default));

        store.Calls.ShouldBe([$"import {missing}", "iterations eval:e1:"]);
    }

    private static ReviewEvalService Service(FakeStore store, string root)
    {
        var settings = Options.Create(new ReviewSettings { EvalSuitesPath = root });
        return new ReviewEvalService(store, null!, null!, new("tester", null, []), new ReviewReadScope(null!, settings, null!), null!, settings);
    }

    private sealed class FakeStore : IReviewEvalScoreStore
    {
        public ReviewRun? Run { get; init; }
        public List<ReviewEvalImportFindingRow> Findings { get; } = [];
        public List<string> Calls { get; } = [];

        public IReviewContextReadStore ContextReads => throw new NotSupportedException();
        public IReviewModelCacheReadStore CacheReads => throw new NotSupportedException();

        public Task<ReviewRun?> ImportRunAsync(ReviewEvalRunRequest request, CancellationToken ct)
        {
            Calls.Add($"import {request.RunId}");
            return Task.FromResult(Run?.Id == request.RunId ? Run : null);
        }

        public Task<List<ReviewEvalImportFindingRow>> ImportFindingsAsync(ReviewRun run, CancellationToken ct)
        {
            Calls.Add($"findings {run.Id}");
            return Task.FromResult(Findings.ToList());
        }

        public Task<List<ReviewEvalTriggerRow>> FirstIterationsAsync(string prefix, CancellationToken ct)
        {
            Calls.Add($"iterations {prefix}");
            return Task.FromResult(new List<ReviewEvalTriggerRow>());
        }

        public Task<Dictionary<Guid, ReviewRun>> ArtifactRunsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewEvalTemplateRunRow>> TemplateRunsAsync(Guid[] runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewEvalWarningRow>> SucceededWarningsAsync(Guid[] runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, ReviewRun>> RunsAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> FindingsAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewNodeExecution>> DecisionsAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, decimal>> SavedAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewNodeExecution>> FanOutsAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewNodeExecution>> CappedAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewNodeExecution>> EvidenceAsync(Guid runId, List<string> evidenceIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, long>> PackTokensAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, ReviewEvalNodeTokensRow>> NodeTokensAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewEvalPricingRow>> PricingAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, decimal>> RunCostsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
    }
}
