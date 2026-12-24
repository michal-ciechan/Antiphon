using System.Text.Json;
using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// The review engine API, first slice (docs/features/012-review-engine/api.md). Not the agent Files
/// review surface, which is <see cref="ReviewEndpoints"/>.
/// </summary>
public static class ReviewRunEndpoints
{
    private static void RequireInstance(ReviewReadScope reads, ReviewViewer viewer, string resource = "Review sources")
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException($"{resource} need instance-wide review access.", "review_instance_scope_required");
    }

    /// <summary>GitHub #278 follow-up: <c>summary-layout</c> renders <see cref="Text"/> (a layout, YAML or JSON) as <see cref="Comment"/>: publish (the default), approval or gate.</summary>
    internal sealed record TemplatePreviewRequest(string Template, string Text, int? Iteration, string? Comment = null);

    public static void MapReviewRunEndpoints(this WebApplication app)
    {
        var review = app.MapGroup("").WithTags("Review engine");
        var runs = review.MapGroup("/api/review-runs");

        review.MapGet("/api/review-extensions", (string? repositoryKey, IReviewExtensionRegistry registry,
            ReviewReadScope reads, ReviewViewer viewer) =>
        {
            RequireInstance(reads, viewer, "Review extensions");
            return Results.Ok(registry.List(repositoryKey));
        }).AllowRepositoryReview();
        review.MapPost("/api/review-extensions/{name}/test", async (string name, ReviewExtensionRequest request,
            IReviewExtensionRegistry registry, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review extensions");
            if (request.Arguments is null || request.Context?.RepositoryKey is not { Length: > 0 } repositoryKey)
                return Results.BadRequest();
            var descriptor = registry.List(repositoryKey).FirstOrDefault(entry =>
                string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
            if (descriptor is null)
                return Results.NotFound();
            if (!descriptor.TestEnabled)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await registry.InvokeAsync(descriptor.Name, request, ct));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32 * 1024)).AllowRepositoryReview();

        // GitHub #100: the Kafka webhook trigger source's health and counts.
        review.MapGet("/api/review-triggers", (ReviewTriggerHealth health, ReviewReadScope reads, ReviewViewer viewer) =>
        {
            RequireInstance(reads, viewer);
            return Results.Ok(health.ToDto());
        }).AllowRepositoryReview();

        review.MapGet("/api/review-triggers/coverage", async (DateTimeOffset? since, string? kind, TimeProvider time,
            IReviewTriggerCoverageStore store, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            var floor = time.GetUtcNow() - ReviewTriggerCoverage.Retention;
            return Results.Ok(await store.ReportAsync(since is { } start && start > floor ? start : floor, kind, ct));
        }).AllowRepositoryReview();

        // GitHub #134: the artifact store's size, free space and last prune; prune now (a dry-run preview unless dryRun=false).
        var artifactsGroup = review.MapGroup("/api/review-artifacts");
        artifactsGroup.MapGet("/status", async (HttpContext http, ReviewArtifactPruner pruner, ReviewReadScope reads, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review artifacts");
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await pruner.StatusAsync(ct));
        }).AllowRepositoryReview();
        artifactsGroup.MapPost("/prune", async (string? dryRun, HttpContext http, ReviewArtifactPruner pruner, ReviewReadScope reads,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review artifacts");
            http.Response.Headers.CacheControl = "no-store";
            var preview = string.IsNullOrWhiteSpace(dryRun) || ParseBool("dryRun", dryRun);
            return Results.Ok(await pruner.PruneAsync(preview, ct));
        }).AllowRepositoryReview();

        // GitHub #68: upstream changes to pinned review sources.
        var sourcesGroup = review.MapGroup("/api/review-sources");
        sourcesGroup.MapGet("/", (ReviewSourceWatcher watcher, ReviewReadScope reads, ReviewViewer viewer) =>
        {
            RequireInstance(reads, viewer);
            return Results.Ok(watcher.Status);
        }).AllowRepositoryReview();
        sourcesGroup.MapPost("/{name}/accept", async (string name, ReviewSourceDecisionRequest request, ReviewSourcePinService service, CancellationToken ct) =>
        {
            var result = await service.AcceptAsync(name, request, ct);
            return result.Activation is { } hold ? Results.Accepted(value: hold) : Results.Ok(result);
        }).AllowRepositoryReview();
        sourcesGroup.MapPost("/{name}/reject", async (string name, ReviewSourceDecisionRequest request, ReviewSourcePinService service, CancellationToken ct) =>
            Results.Ok(await service.RejectAsync(name, request, ct))).AllowRepositoryReview();
        // GitHub #119: an agent drafts the conversion of a moved source into its declared outputs (Review:SourceDraftChain).
        sourcesGroup.MapPost("/{name}/draft", async (string name, ReviewSourcePinService service, CancellationToken ct) =>
            Results.Ok(await service.DraftAsync(name, ct))).AllowRepositoryReview();
        sourcesGroup.MapGet("/{name}/history",async (string name, ReviewSourcePinService service, CancellationToken ct) =>
            Results.Ok(await service.HistoryAsync(name, ct))).AllowRepositoryReview();
        sourcesGroup.MapPost("/check", async (ReviewSourceWatcher watcher, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            return Results.Ok(await watcher.CheckAndAdvanceEvidenceAsync(ct));
        }).AllowRepositoryReview();

        // CARD-2164: the instance workflow overlay re-merge gate. The same instance check as review sources. No store on the read.
        var overlayGroup = review.MapGroup("/api/review-workflow-overlay/remerge");
        overlayGroup.MapGet("/", async (HttpContext http, ReviewWorkflowOverlayReMerge gate, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await gate.GetAsync(ct));
        }).AllowRepositoryReview();
        overlayGroup.MapPost("/accept", async (ReviewSourceDecisionRequest request, ReviewWorkflowOverlayReMerge gate, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            var result = await gate.AcceptAsync(request, ct);
            return result.Activation is { } hold ? Results.Accepted(value: hold) : Results.Ok(result);
        }).AllowRepositoryReview();
        overlayGroup.MapPost("/reject", async (ReviewSourceDecisionRequest request, ReviewWorkflowOverlayReMerge gate, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            return Results.Ok(await gate.RejectAsync(request, ct));
        }).AllowRepositoryReview();

        // GitHub #177: the layer bundles, their pins, and each override's lock state and drift (hash comparison only), as the watcher's
        // last pass found them (checked now when it has not run yet); a flagged item names the watched upstream whose re-merge it requests.
        var layersGroup = review.MapGroup("/api/review-layers");
        layersGroup.MapGet("/", async (HttpContext http, ReviewSourceWatcher watcher, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(watcher.LayerReport ?? await watcher.CheckLayersAsync(ct));
        }).AllowRepositoryReview();
        layersGroup.MapPost("/check", async (ReviewSourceWatcher watcher, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            await watcher.CheckAsync(ct);
            return Results.Ok(await watcher.CheckLayersAsync(ct));
        }).AllowRepositoryReview();

        // GitHub #94: regression evals: replay a suite of cases as dry runs and score them.
        var evals = review.MapGroup("/api/review-evals");
        evals.MapGet("/suites", (ReviewEvalService service) => Results.Ok(service.ListSuites())).AllowRepositoryReview();
        // GitHub #207: every case of a suite read and checked (parse and field errors, ignored fields) without running it.
        evals.MapGet("/suites/{suite}/validate", (string suite, HttpContext http, ReviewEvalService service) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(service.ValidateSuite(suite));
        }).AllowRepositoryReview();
        // GitHub #294: preview=true checks the start and answers what the cache is expected to serve, making no run.
        evals.MapPost("/runs", async (ReviewEvalStartRequest request, bool? preview, ReviewEvalService service, CancellationToken ct) =>
            preview == true ? Results.Ok(await service.PreviewAsync(request, ct)) : Results.Accepted(value: await service.StartAsync(request, ct)))
            .AllowRepositoryReview();
        evals.MapGet("/activation", async (HttpContext http, ReviewActivationEvalGate gate, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await gate.ListAsync(ct));
        }).AllowRepositoryReview();
        evals.MapPost("/suites/{suite}/import", async (string suite, ReviewEvalImportRequest request, ReviewEvalService service, CancellationToken ct) =>
            Results.Ok(await service.ImportRunAsync(suite, request, ct))).AllowRepositoryReview();
        // GitHub #165: the eval list (local and imported), newest first, by suite and variant.
        evals.MapGet("/runs", async (string? suite, string? variant, int? limit, HttpContext http, ReviewEvalService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ListAsync(suite, variant, limit, ct));
        }).AllowRepositoryReview();
        // GitHub #206: scored against each case as the eval started; expectations=current re-scores against the suite's files now.
        evals.MapGet("/runs/{evalId}", async (string evalId, string? baseline, string? expectations, ReviewEvalService service, CancellationToken ct) =>
            Results.Ok(await service.ScoreAsync(evalId, baseline, expectations, ct))).AllowRepositoryReview();
        // GitHub #165: N evals of one suite, variants by case, and their traces aligned node by node.
        evals.MapGet("/compare", async (string? evals, HttpContext http, ReviewEvalService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.CompareAsync(evals, ct));
        }).AllowRepositoryReview();
        evals.MapGet("/compare/trace-diff", async (string? evals, HttpContext http, ReviewEvalService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.TraceDiffManyAsync(evals, ct));
        }).AllowRepositoryReview();
        // GitHub #165: named variants (stored, versioned by revision) and runs imported from elsewhere.
        evals.MapGet("/variants", async (ReviewEvalService service, CancellationToken ct) =>
            Results.Ok(await service.ListVariantsAsync(ct))).AllowRepositoryReview();
        evals.MapGet("/variants/{name}", async (string name, ReviewEvalService service, CancellationToken ct) =>
            Results.Ok(await service.GetVariantAsync(name, ct))).AllowRepositoryReview();
        evals.MapPost("/variants", async (ReviewEvalVariantRequest request, ReviewEvalService service, CancellationToken ct) =>
            Results.Ok(await service.SaveVariantAsync(null, request, ct))).AllowRepositoryReview();
        evals.MapPut("/variants/{name}", async (string name, ReviewEvalVariantRequest request, ReviewEvalService service, CancellationToken ct) =>
            Results.Ok(await service.SaveVariantAsync(name, request, ct))).AllowRepositoryReview();
        evals.MapDelete("/variants/{name}", async (string name, ReviewEvalService service, CancellationToken ct) =>
        {
            await service.DeleteVariantAsync(name, ct);
            return Results.NoContent();
        }).AllowRepositoryReview();
        evals.MapPost("/imports", async (ReviewEvalImportBundleRequest request, ReviewEvalService service, CancellationToken ct) =>
                Results.Ok(await service.ImportBundleAsync(request, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32 * 1024 * 1024)).AllowRepositoryReview();
        // GitHub #165 follow-up: a layer bundle at a ref (org, a team or a facet at a branch or commit of its bundle repo) run against the
        // current pin on the golden set, and the verdict of the two evals.
        evals.MapPost("/layer-candidates", async (Antiphon.Server.Application.Review.Layers.ReviewLayerCandidateEvalRequest request, ReviewEvalService service,
            CancellationToken ct) => Results.Accepted(value: await service.StartLayerCandidateAsync(request, ct))).AllowRepositoryReview();
        evals.MapGet("/layer-candidates/{evalId}", async (string evalId, string? baseline, HttpContext http, ReviewEvalService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.LayerCandidateAsync(evalId, baseline, null, ct));
        }).AllowRepositoryReview();
        // GitHub #130: each case's run against the baseline eval's run, node by node, from the runs' traces (#112).
        evals.MapGet("/runs/{evalId}/trace-diff", async (string evalId, string? baseline, HttpContext http, ReviewEvalService service,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.TraceDiffAsync(evalId, baseline, ct));
        }).AllowRepositoryReview();

        evals.MapGet("/runs/{evalId}/artifacts", async (string evalId, HttpContext http, ReviewEvalService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ExportArtifactsAsync(evalId, ct));
        }).AllowRepositoryReview();
        evals.MapPost("/replay", (ReviewEvalArtifactBundle bundle, HttpContext http, ReviewEvalService service) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(service.Replay(bundle));
        }).AllowRepositoryReview();
        evals.MapPost("/compare-packs", (ReviewEvalPackComparisonRequest request, HttpContext http, ReviewEvalService service) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(service.ComparePacks(request));
        }).AllowRepositoryReview();

        // GitHub #153: the projected reviewer group plan (groups, models, estimated cost) for a check set and policy, under each
        // routed grouping, so the cost of a routing change is visible before it is deployed. Never calls a model.
        review.MapPost("/api/review-routing/plan", (ReviewGroupPlanRequest? request, HttpContext http,
            Antiphon.Server.Application.Review.Checks.ReviewCheckCatalogue catalogue, IOptions<ReviewPolicySettings> policy,
            IOptions<ReviewReviewerSettings> reviewers, IOptions<ReviewAgentSettings> agents, IOptions<ReviewSettings> settings,
            IOptions<ReviewCompletionSettings> completions, IOptions<ReviewContextSelectionSettings> context, ReviewReadScope reads, ReviewViewer viewer) =>
        {
            RequireInstance(reads, viewer, "Reviewer routing plans");
            http.Response.Headers.CacheControl = "no-store";
            var set = catalogue.LoadLocal();
            var plan = ReviewGroupPlanner.Plan(set.Checks, request ?? new ReviewGroupPlanRequest(), policy.Value, reviewers.Value, agents.Value,
                settings.Value.Providers, completions.Value, context.Value.Packs.Mode == ReviewPackContextMode.UnitsPerCheck);
            return Results.Ok(plan with { Problems = [.. set.Problems, .. plan.Problems] });
        }).AllowRepositoryReview();

        // GitHub #116: `status` is one status or a list (comma-separated or repeated); `active=true` leaves finished runs out.
        // GitHub #165: `eval`, `suite`, `case` and `variant` keep the list to eval case runs with those labels.
        // GitHub #236: `author` keeps PRs by that login; `author=me` is the viewer.
        // GitHub #280: `q` is a review list query (qualifiers, OR, parentheses, negation, free text); one that does not read is a 400.
        // GitHub #281: each run lists the viewer's sections it matches; `groupBy=sections` also returns the runs placed in the sections.
        runs.MapGet("/", async (string[]? status, string? repo, string? stage, string? q, string? gate, string? active,
                [Microsoft.AspNetCore.Mvc.FromQuery(Name = "eval")] string? evalId, string? suite,
                [Microsoft.AspNetCore.Mvc.FromQuery(Name = "case")] string? evalCase, string? variant, string? author, string? groupBy,
                ReviewService service, ReviewRunQueryService queries, ReviewQueueSectionService sections, CancellationToken ct) =>
        {
            if (groupBy is not (null or "" or "sections"))
                throw new BadRequestException($"groupBy '{groupBy}' is not sections.");
            var list = await service.ListRunsAsync(ParseStatuses(status), repo, ParseEnum<ReviewStage>("stage", stage), null,
                ParseEnum<ReviewGateKind>("gate", gate), ParseBool("active", active), ct,
                new ReviewRunEvalFilter(evalId, suite, evalCase, variant) is { Any: true } eval ? eval : null, author,
                await queries.MatcherAsync(q, ct));
            if (groupBy == "sections")
                return Results.Ok(list with { Groups = await sections.GroupAsync(list.Items, ct, q) });
            if (await sections.TaggerAsync(ct) is { } tag)
                foreach (var run in list.Items)
                    tag(run);
            return Results.Ok(list);
        }).AllowRepositoryReview();

        runs.MapGet("/kpis", async (ReviewService service, CancellationToken ct) => Results.Ok(await service.GetKpisAsync(ct)))
            .AllowRepositoryReview();

        // GitHub #157: the credential profiles, who may use them, their caps and what their calls cost (instance-wide access only).
        // GitHub #158: each with its keys' fingerprints and last-changed times, never a value.
        runs.MapGet("/credential-profiles", async (ReviewService service, CancellationToken ct) =>
                Results.Ok(await service.ListCredentialProfilesAsync(ct)))
            .AllowRepositoryReview();

        // GitHub #158: the credential keys (fingerprints, never values), and a forced re-read of every key file and configuration
        // source. Instance administrators only; no repository-scoped admission.
        review.MapGet("/api/admin/credentials", (ReviewService service) => Results.Ok(service.ListCredentialKeys()));
        review.MapPost("/api/admin/credentials/reload", (ReviewService service) => Results.Ok(service.ReloadCredentials()));

        runs.MapPost("/", async (CreateReviewRunRequest request, HttpContext http, ReviewService service, CancellationToken ct) =>
        {
            // GitHub #113: a BYOA key reaches this route with reviews.dryrun; a run that writes to the code host needs reviews.write.
            ByoaRequest.RequireScope(http, request.DryRun ? ByoaScopes.ReviewsDryRun : ByoaScopes.ReviewsWrite);
            // The PR's open run comes back as 200 with existing: true (GH-56); a new run is 201.
            var run = await service.CreateRunAsync(request, ct);
            return run.Existing ? Results.Ok(run) : Results.Created($"/api/review-runs/{run.Id}", run);
        }).AllowRepositoryReview();

        // The "New review" text box: what the typed text is (a PR link, a shorthand, a local folder, or a cheap model's
        // reading of anything else) and how it was read. Creates nothing; the client posts the answer's request to "/".
        runs.MapPost("/resolve", async (ResolveReviewIntakeRequest request, ReviewIntakeResolutionService service, CancellationToken ct) =>
            Results.Ok(await service.ResolveAsync(request.Text, ct)));

        // Demo data for the UI's http mode; off unless Review:DemoSeedEnabled (on by default in Development).
        runs.MapPost("/demo", async (IOptions<ReviewSettings> settings, ReviewReadScope reads, ReviewViewer viewer, ReviewDemoSeeder seeder, ReviewService service, CancellationToken ct) =>
        {
            if (!settings.Value.DemoSeedEnabled)
                throw new NotFoundException("Review demo seeding", "demo", "Review demo seeding is disabled (Review:DemoSeedEnabled).");
            if (!reads.HasInstanceScope(viewer))
                throw new ForbiddenException("Demo seeding needs instance-wide review access.", "review_instance_scope_required");
            var ids = await seeder.SeedAsync(ct);
            return Results.Ok(await service.GetSummariesAsync(ids, ct));
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}", async (Guid id, ReviewService service, CancellationToken ct) => Results.Ok(await service.GetRunAsync(id, ct)))
            .AllowRepositoryReview();

        // GitHub #344: the viewer ignores the run's pull request in their own review queue (every run and round of it), or stops ignoring
        // it. Both return the run as the lists show it (ignoredByMe, ignoreCount, ignoredBy).
        runs.MapPut("/{id:guid}/ignore", async (Guid id, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.SetIgnoredAsync(id, ignore: true, ct))).AllowRepositoryReview();
        runs.MapDelete("/{id:guid}/ignore", async (Guid id, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.SetIgnoredAsync(id, ignore: false, ct))).AllowRepositoryReview();

        // The viewer has this review open now; answers when they last did, for "Since you were here".
        runs.MapPost("/{id:guid}/visit", async (Guid id, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.VisitAsync(id, ct))).AllowRepositoryReview();

        runs.MapPost("/{id:guid}/events/replay", async (Guid id, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewKafkaEventSettings> settings, IReviewOutboxDispatcher outbox, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review event replays");
            if (!settings.Value.Enabled)
                throw new ConflictException("Review Kafka events are disabled.", "review_events_disabled");

            var requeued = await outbox.ReplayAsync(id, ct) ?? throw new NotFoundException("Review run", id);
            return Results.Accepted(value: new { requeued });
        }).AllowRepositoryReview();

        var deadLetters = review.MapGroup("/api/review-events/dead-letters");
        deadLetters.MapGet("/", async (long? after, int? limit, ReviewReadScope reads, ReviewViewer viewer,
            IReviewOutboxDispatcher outbox, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review dead letters");
            return Results.Ok(await outbox.ListDeadLettersAsync(after ?? 0, Math.Clamp(limit ?? 50, 1, 200), ct));
        }).AllowRepositoryReview();
        deadLetters.MapPost("/{id:guid}/retry", async (Guid id, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewKafkaEventSettings> settings, IReviewOutboxDispatcher outbox, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review dead-letter retries");
            if (!settings.Value.Enabled)
                throw new ConflictException("Review Kafka events are disabled.", "review_events_disabled");
            if (!await outbox.RetryDeadLetterAsync(id, ct))
                throw new NotFoundException("Review dead letter", id);
            return Results.Accepted();
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/executions/{executionId:guid}/summary", async (Guid id, Guid executionId, int? offset, int? limit,
            HttpContext http, ReviewExecutionSummaryReadService summaries, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await summaries.ReadPageAsync(id, executionId, offset ?? 0, limit, ct));
        }).AllowRepositoryReview();

        // GitHub #167: an execution's structured output (collate candidates, verify kept and dropped, publish placement),
        // read through the viewer's scope, redacted and capped.
        runs.MapGet("/{id:guid}/executions/{executionId:guid}/output", async (Guid id, Guid executionId, HttpContext http,
            ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await artifacts.ReadOutputAsync(id, executionId, ct));
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/executions/{executionId:guid}/template-render", async (Guid id, Guid executionId,
            HttpContext http, ReviewReadScope reads, ReviewViewer viewer, ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Rendered review templates");
            http.Response.Headers.CacheControl = "no-store";
            var render = await artifacts.ReadTemplateRenderAsync(id, executionId, ct);
            return render is null ? Results.NotFound() : Results.Content(render, "application/json");
        }).AllowRepositoryReview();

        runs.MapPost("/{id:guid}/template-preview", async (Guid id, TemplatePreviewRequest request, HttpContext http,
            ReviewReadScope reads, ReviewViewer viewer, IReviewStore store, IReviewWalkStore walkStore, IUnitOfWork work,
            ReviewWorkflowService workflows, TimeProvider time, CancellationToken ct) =>
        {
            RequireInstance(reads, viewer, "Review template previews");
            http.Response.Headers.CacheControl = "no-store";
            if (request.Template is not ("categorise" or "select" or "packs" or "verify" or "publish" or "summary-layout")
                || string.IsNullOrWhiteSpace(request.Text) || request.Comment is not (null or "publish" or "approval" or "gate"))
                return Results.BadRequest();
            var run = await store.FindRunAsync(ReviewRunScope.Instance, id, ReviewRunGraph.Walk, tracked: false, ct)
                ?? throw reads.RunNotFound(id);
            var iteration = request.Iteration is int number
                ? run.Iterations.FirstOrDefault(item => item.Iteration == number)
                : run.Iterations.MaxBy(item => item.Iteration);
            if (iteration is null)
                return Results.NotFound();
            var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
            var walk = new ReviewWalk(http.RequestServices, walkStore, work, run, iteration, workflow, time);
            IReadOnlyDictionary<string, int>? sectionCharacters = null;
            IReadOnlyList<string>? truncated = null;
            try
            {
                void Inspect(IReadOnlyDictionary<string, int> sizes, IReadOnlyList<string> dropped) =>
                    (sectionCharacters, truncated) = (sizes, dropped);
                var rendered = request.Template switch
                {
                    "publish" => await ReviewSummaryRenderer.PreviewAsync(walk, request.Text, Inspect, ct),
                    // GitHub #278 follow-up: a summary layout against the stored run, as the summary, the approval or the gate comment.
                    "summary-layout" => request.Comment switch
                    {
                        "approval" => await ReviewDecideSteps.PreviewApprovalAsync(walk, ReviewSummaryLayout.Parse(request.Text), ct),
                        "gate" => await ReviewDecideSteps.PreviewGateAsync(walk, ReviewSummaryLayout.Parse(request.Text), ct),
                        _ => await ReviewSummaryRenderer.PreviewLayoutAsync(walk, ReviewSummaryLayout.Parse(request.Text), ct),
                    },
                    _ => await ReviewStateTemplate.TryBuildAsync(walk, request.Template, ct, preview: request.Text, inspect: Inspect),
                };
                return Results.Ok(new { rendered, sectionCharacters, truncated });
            }
            catch (FormatException ex)
            {
                throw new BadRequestException(ex.Message, "invalid_review_template");
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024)).AllowRepositoryReview();

        // The run, or some of its executions, as one zip (2026-12-17: download any agent, group or decision step): repeated
        // execution and node (a workflow step id) pick executions, iteration and item narrow them, include picks what each
        // carries (inputs, outputs, transcripts, trace, decisions; blank is all). No selection is the whole run.
        runs.MapGet("/{id:guid}/artifacts.zip", async (Guid id,
            [Microsoft.AspNetCore.Mvc.FromQuery(Name = "execution")] Guid[]? execution,
            [Microsoft.AspNetCore.Mvc.FromQuery(Name = "node")] string[]? node, int? iteration, string? item, string? include, HttpContext http,
            ReviewRunDownloadService downloads, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var download = await downloads.ExportAsync(id, ReviewDownloadSelection.Parse(execution, node, iteration, item, include), ct);
            return Results.File(download.Content, "application/zip", download.FileName);
        }).AllowRepositoryReview();

        foreach (var segment in new[] { "executions", "nodes" })
        {
            var route = "/{id:guid}/" + segment + "/{executionId:guid}/artifacts";
            runs.MapGet(route, async (Guid id, Guid executionId,
                HttpContext http, ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await artifacts.ListAsync(id, executionId, ct));
            }).AllowRepositoryReview();

            runs.MapGet(route + "/{part}", async (Guid id, Guid executionId, string part,
                int? attempt, int? offset, int? limit, HttpContext http, ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await artifacts.ReadPageAsync(id, executionId, part, attempt, offset ?? 0, limit, ct));
            }).AllowRepositoryReview();
        }

        // GitHub #171: an execution's model-call records (one per call), and one by the call id its trace span carries.
        runs.MapGet("/{id:guid}/executions/{executionId:guid}/calls", async (Guid id, Guid executionId, HttpContext http,
            ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await artifacts.ListCallsAsync(id, executionId, ct));
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/executions/{executionId:guid}/calls/{callId:guid}", async (Guid id, Guid executionId, Guid callId,
            HttpContext http, ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await artifacts.ReadCallAsync(id, executionId, callId, ct));
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/executions/{executionId:guid}/transcripts", async (Guid id, Guid executionId,
            Guid? taskId, HttpContext http, ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await artifacts.ListTranscriptsAsync(id, executionId, taskId, ct));
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/executions/{executionId:guid}/transcripts/{part}", async (Guid id, Guid executionId,
            string part, int attempt, Guid? taskId, int? offset, HttpContext http,
            ReviewExecutionArtifactReadService artifacts, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await artifacts.ReadTranscriptEventsAsync(id, executionId, part, attempt, taskId, offset ?? 0, ct));
        }).AllowRepositoryReview();

        // GitHub #136: an execution's model-call cache lookup: the key manifest, a hit's origin, a miss's nearest earlier entries.
        runs.MapGet("/{id:guid}/nodes/{executionId:guid}/cache", async (Guid id, Guid executionId, HttpContext http,
            ReviewModelCacheReadService cache, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await cache.GetAsync(id, executionId, ct));
        }).AllowRepositoryReview();

        // GitHub #112: the run as one trace, OTLP/JSON (default) or JSONL, from what the run already keeps.
        // GitHub #127: ?sessions=true adds each delegated reviewer's session transcript as chat and execute_tool spans.
        // GitHub #147: ?sessions=true also adds one-shot reviewers' retained transcripts; ?content=true exports their text.
        runs.MapGet("/{id:guid}/trace", async (Guid id, string? format, bool? sessions, bool? content, HttpContext http,
            ReviewTraceExportService traces, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var document = await traces.ExportAsync(id, format, sessions ?? false, content ?? false, ct);
            return TraceDocument(http, document);
        }).AllowRepositoryReview();

        // GitHub #147: one execution's retained attempts and transcripts (Claude, Codex, Grok) as one trace, content opt-in.
        runs.MapGet("/{id:guid}/executions/{executionId:guid}/trace", async (Guid id, Guid executionId, string? format, int? attempt,
            string? part, bool? content, HttpContext http, ReviewExecutionTraceService traces, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var document = await traces.ExportAsync(id, executionId, format, attempt, part, content ?? false, ct);
            return TraceDocument(http, document);
        }).AllowRepositoryReview();

        // GitHub #217: PR explainer decks. The run's decks and every readable deck of its PR; one deck's story and hunks JSON; the
        // single-file HTML download; on-demand generation; and the published story schema. A viewer who cannot read the run gets 403.
        // GitHub #374: what the change does, from a deck the run already has.
        runs.MapGet("/{id:guid}/about", async (Guid id, ReviewDeckService decks, CancellationToken ct) => Results.Ok(await decks.AboutAsync(id, ct)));

        runs.MapGet("/{id:guid}/decks", async (Guid id, HttpContext http, ReviewDeckService decks, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await decks.ListAsync(id, ct));
        }).AllowRepositoryReview();

        runs.MapPost("/{id:guid}/decks", async (Guid id, ReviewDeckGenerateRequest? request, ReviewDeckService decks, CancellationToken ct) =>
        {
            var deck = await decks.GenerateAsync(id, request, ct);
            return Results.Created($"/api/review-runs/{id:D}/decks/{deck.Id:D}", deck);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024)).AllowRepositoryReview();

        // GitHub #218: the first open of the deck (lazy): the cached deck at the run's head and prompt version, else one generation call.
        // GitHub #219: ?kind= picks a per-PR deck kind (reviewer, release, summary); each kind has its own cache key and deck.
        // GitHub #317: ?kind=finding&finding=F3 opens the deck for one finding of the run (its key or id), cached by finding and lines.
        runs.MapPost("/{id:guid}/decks/open", async (Guid id, string? kind, string? finding, ReviewDeckService decks, CancellationToken ct) =>
            Results.Ok(ReviewDeckKinds.IsFinding(kind ?? "") || !string.IsNullOrWhiteSpace(finding)
                ? await decks.OpenFindingAsync(id, finding, ct)
                : await decks.OpenAsync(id, ct, kind))).AllowRepositoryReview();

        // GitHub #219: a deck over several pull requests (a linked change, or every PR merged between two refs): served from the cache
        // when the same PRs are pinned at the same heads, else one generation call.
        runs.MapPost("/{id:guid}/decks/multi", async (Guid id, ReviewDeckMultiRequest request, ReviewDeckService decks, CancellationToken ct) =>
        {
            var opened = await decks.MultiAsync(id, request, ct);
            return opened.Cached ? Results.Ok(opened) : Results.Created($"/api/review-runs/{id:D}/decks/{opened.Deck.Id:D}", opened);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024)).AllowRepositoryReview();

        // GitHub #218: regenerate one slide (1-based) with one call; the other slides stay, the slide's earlier versions are kept.
        runs.MapPost("/{id:guid}/decks/{deckId:guid}/slides/{slide:int}/regenerate", async (Guid id, Guid deckId, int slide, ReviewDeckService decks,
            CancellationToken ct) => Results.Ok(await decks.RegenerateSlideAsync(id, deckId, slide, ct))).AllowRepositoryReview();

        // GitHub #218 (reopened): open one slide (1-based) of an outline-first deck: a written slide with no call, a pending one written now
        // with one call for that slide only and kept in the deck for every later viewer.
        runs.MapPost("/{id:guid}/decks/{deckId:guid}/slides/{slide:int}/open", async (Guid id, Guid deckId, int slide, ReviewDeckService decks,
            CancellationToken ct) => Results.Ok(await decks.OpenSlideAsync(id, deckId, slide, ct))).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/decks/{deckId:guid}", async (Guid id, Guid deckId, HttpContext http, ReviewDeckService decks, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await decks.GetAsync(id, deckId, ct));
        }).AllowRepositoryReview();

        runs.MapGet("/{id:guid}/decks/{deckId:guid}/download", async (Guid id, Guid deckId, HttpContext http, ReviewDeckService decks,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var (html, name) = await decks.DownloadAsync(id, deckId, ct);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", name);
        }).AllowRepositoryReview();

        // GitHub #315: a deck's screenshot, read through the code host from the PR's own repository.
        runs.MapGet("/{id:guid}/decks/{deckId:guid}/images/{image}", async (Guid id, Guid deckId, string image, HttpContext http, ReviewDeckService decks,
            CancellationToken ct) =>
        {
            var (bytes, type) = await decks.ImageAsync(id, deckId, image, ct);
            http.Response.Headers.CacheControl = "private, max-age=3600";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(bytes, type);
        }).AllowRepositoryReview();

        review.MapGet("/api/review-decks/schema", () => Results.Content(ReviewDeckSchema.Json, "application/schema+json"))
            .AllowRepositoryReview();

        runs.MapGet("/{id:guid}/findings", async (Guid id, string? status, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.ListFindingsAsync(id, ParseEnum<ReviewFindingStatus>("status", status), ct)))
            .AllowRepositoryReview();

        // GitHub #274: every lookup the reviewers made (reads, greps with patterns, globs), per iteration and group, with repeats across groups.
        runs.MapGet("/{id:guid}/context-reads", async (Guid id, ReviewContextLookupQuery query, CancellationToken ct) =>
            Results.Ok(await query.ForRunAsync(id, ct)))
            .AllowRepositoryReview();

        // GitHub #79: candidates collate and the verifier dropped, and a JSON export of all three kinds.
        runs.MapGet("/{id:guid}/findings/dropped", async (Guid id, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.ListDroppedFindingsAsync(id, ct)))
            .AllowRepositoryReview();
        runs.MapGet("/{id:guid}/findings/export", async (Guid id, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.ExportFindingsAsync(id, ct)))
            .AllowRepositoryReview();

        // A reviewer's context pack as text, for a reviewer task whose pack is too large to inline in its brief.
        runs.MapGet("/{id:guid}/packs/{iteration:int}/{group}", async (Guid id, int iteration, string group,
            HttpContext http, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var taskToken = http.User.Identity is { IsAuthenticated: true, AuthenticationType: ReviewViewer.AuthScheme }
                ? null : http.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault();
            var content = await reads.GetContextPackAsync(viewer, id, iteration, group, taskToken, ct)
                ?? throw reads.NotFound("Review context pack", $"{id}/{iteration}/{group}",
                    $"Review run {id} has no context pack for group '{group}' in iteration {iteration}.");
            return Results.Text(content, "text/markdown; charset=utf-8");
        }).WithMetadata(new ReviewerTaskPackEndpoint()).AllowRepositoryReview();

        runs.MapPost("/{id:guid}/refresh", async (Guid id, ReviewService service, CancellationToken ct) =>
        {
            await service.RefreshAsync(id, ct);
            return Results.Accepted();
        }).AllowRepositoryReview();

        // GitHub #88: post a dry run's recorded review now, without re-running the models.
        runs.MapPost("/{id:guid}/publish-dry-run", async (Guid id, bool? approve, HttpContext http, ReviewService service, CancellationToken ct) =>
        {
            // GitHub #144: the route row needs reviews.write (this posts to the code host); approving also needs reviews.approve.
            if (approve == true)
                ByoaRequest.RequireScope(http, ByoaScopes.ReviewsApprove);
            return Results.Ok(await service.PublishDryRunAsync(id, approve == true, ct));
        }).AllowRepositoryReview();

        // GitHub #145 item 3: promote a dry run to a live run on the same head; it publishes what it recorded and continues
        // from the step it stopped at. The route row needs reviews.write; posting a recorded approval also needs reviews.approve.
        runs.MapPost("/{id:guid}/promote-dry-run", async (Guid id, bool? approve, HttpContext http, ReviewService service, CancellationToken ct) =>
        {
            if (approve == true)
                ByoaRequest.RequireScope(http, ByoaScopes.ReviewsApprove);
            return Results.Ok(await service.PromoteDryRunAsync(id, approve == true, ct));
        }).AllowRepositoryReview();

        // GitHub #145 item 2: publish every unposted dry run whose PR is open and still at the recorded head; preview=true posts nothing.
        runs.MapPost("/publish-dry-runs", async (string? repo, int? maxAgeDays, string? outcome, bool? approve, bool? preview, HttpContext http,
            ReviewService service, CancellationToken ct) =>
        {
            // The route row needs reviews.read (a preview reads); posting needs reviews.write, and approving also reviews.approve.
            if (preview != true)
            {
                ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
                if (approve == true)
                    ByoaRequest.RequireScope(http, ByoaScopes.ReviewsApprove);
            }
            return Results.Ok(await service.PublishDryRunsAsync(
                new ReviewDryRunBulkPublishRequest(repo, maxAgeDays, outcome, approve == true, preview == true), ct));
        }).AllowRepositoryReview();

        // GitHub #66: close out the PR's review conversations, also on a merged or closed run.
        runs.MapPost("/{id:guid}/reconcile", async (Guid id, bool? comment, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.ReconcileAsync(id, comment == true, ct))).AllowRepositoryReview();

        runs.MapPost("/{id:guid}/fix-check", async (Guid id, ReviewRoundRequest? request, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.CheckFixesAsync(id, request?.SteerPrompt, ct))).AllowRepositoryReview();

        // An explicit close (GH-56): ends outstanding work and keeps the history; 404 out of scope, 409 when merged.
        runs.MapPost("/{id:guid}/close", async (Guid id, CloseReviewRunRequest? request, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.CloseAsync(id, request?.Reason, ct)))
            .AllowRepositoryReview();

        // GitHub #373: ends the round, not the review; 409 when no round runs or its findings are being posted.
        runs.MapPost("/{id:guid}/stop-round", async (Guid id, StopReviewRoundRequest? request, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.StopRoundAsync(id, request?.Reason, ct)))
            .AllowRepositoryReview();

        // A gated click names the gate the viewer saw. A plain round cannot decide a newly opened gate.
        runs.MapPost("/{id:guid}/rounds", async (Guid id, ReviewRoundRequest? request,
            [Microsoft.AspNetCore.Mvc.FromHeader(Name = "X-Review-Gate-Id")] Guid? expectedGateId,
            ReviewService service, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await service.RequestRoundFromViewerAsync(id, request?.SteerPrompt, viewer.Login, expectedGateId, ct)))
            .AllowRepositoryReview();

        // CARD-2540 (GitHub #297): pause or resume automatic rounds on the run's PR (as /antiphon pause and resume do), with an optional
        // reason and auto-resume time (`until`); answers with the run, whose `paused` says who, when, why and until when. 404 out of scope; 409 on a dry, finished or non-PR run.
        runs.MapPost("/{id:guid}/pause", async (Guid id, ReviewRunPauseRequest? request, ReviewService service, ReviewPoller poller,
                ReviewViewer viewer, CancellationToken ct) =>
            {
                await poller.ChangePauseAsync(await service.GetRunAsync(id, ct), pause: true, request?.Reason, viewer.Login, ct, request?.Until);
                return Results.Ok(await service.GetRunAsync(id, ct));
            })
            .AllowRepositoryReview();
        runs.MapPost("/{id:guid}/resume", async (Guid id, ReviewRunResumeRequest? request, ReviewService service, ReviewPoller poller,
                ReviewViewer viewer, CancellationToken ct) =>
            {
                await poller.ChangePauseAsync(await service.GetRunAsync(id, ct), pause: false, request?.Reason, viewer.Login, ct);
                return Results.Ok(await service.GetRunAsync(id, ct));
            })
            .AllowRepositoryReview();

        // GitHub #133: a dismissal or a cleared blocker made with a BYOA key answers with the approval hint.
        runs.MapPost("/{id:guid}/responses", async (Guid id, BatchFindingResponsesRequest request, HttpContext http, ReviewService service, CancellationToken ct) =>
            ByoaRequest.OkWithApprovalHint(http, await service.RespondBatchAsync(id, request, ct),
                request.Responses?.Any(r => IsApprovingResponse(r.Action)) == true))
            .AllowRepositoryReview();

        review.MapPost("/api/review-findings/{id:guid}/responses", async (Guid id, FindingResponseRequest request, HttpContext http, ReviewService service, CancellationToken ct) =>
            ByoaRequest.OkWithApprovalHint(http, await service.RespondAsync(id, request, ct), IsApprovingResponse(request.Action)))
            .AllowRepositoryReview();

        // GitHub #363: Retry now: the finding's (or the run's) failed code-host syncs are pending again and synced at once.
        review.MapPost("/api/review-findings/{id:guid}/sync/retry",
                async (Guid id, ReviewService service, [Microsoft.AspNetCore.Mvc.FromServices] ReviewFindingSync sync, CancellationToken ct) =>
                    Results.Ok(await sync.RetryAsync(await service.RequireFindingRunAsync(id, ct), id, ct)))
            .AllowRepositoryReview();
        runs.MapPost("/{id:guid}/sync/retry",
                async (Guid id, ReviewService service, [Microsoft.AspNetCore.Mvc.FromServices] ReviewFindingSync sync, CancellationToken ct) =>
                {
                    await service.RequireRunAsync(id, ct);
                    return Results.Ok(await sync.RetryAsync(id, null, ct));
                })
            .AllowRepositoryReview();

        // GitHub #320: Confirm fixed or Still present on a finding's unconfirmed fix-check verdict.
        review.MapPost("/api/review-findings/{id:guid}/fix-verdict",
                async (Guid id, FixVerdictDecisionRequest request, ReviewService service, CancellationToken ct) =>
                    Results.Ok(await service.DecideFixVerdictAsync(id, request, ct)))
            .AllowRepositoryReview();

        // GitHub #190: a person corrects what a classified reply means; the correction is a learn signal of its own.
        review.MapPost("/api/review-findings/{id:guid}/events/{eventId:guid}/intent",
                async (Guid id, Guid eventId, ReplyIntentCorrectionRequest request, ReviewService service, CancellationToken ct) =>
                    Results.Ok(await service.CorrectReplyIntentAsync(id, eventId, request, ct)))
            .AllowRepositoryReview();

        // GitHub #280: `q` filters the queue with the review list query syntax, as on the runs list.
        // GitHub #281: each item's run lists the viewer's sections it matches.
        review.MapGet("/api/review-queue", async (string? scope, string? login, string? q, ReviewService service, ReviewRunQueryService queries,
                ReviewQueueSectionService sections, CancellationToken ct) =>
        {
            var queue = await service.GetQueueAsync(scope, login, ct, await queries.MatcherAsync(q, ct));
            if (await sections.TaggerAsync(ct) is { } tag)
                foreach (var item in queue.Items)
                    tag(item.Run);
            return Results.Ok(queue);
        }).AllowRepositoryReview();

        // GitHub #280: the named filter chips (instance, org and team layers), the viewer's own saved filters and toggles, and the
        // query syntax's qualifiers for the "?" help.
        review.MapGet("/api/review-queue-filters", async (HttpContext http, ReviewQueueFilterService filters, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await filters.GetAsync(ct));
        }).AllowRepositoryReview();
        review.MapPut("/api/review-queue-filters", async (ReviewQueueFilterPreferencesUpdate update, ReviewQueueFilterService filters,
                CancellationToken ct) => Results.Ok(await filters.SetAsync(update, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024)).AllowRepositoryReview();

        // GitHub #281: the viewer's sections (built-in, configured at the instance, org and team layers, and their own) in order, and
        // which they collapsed or hid; PUT saves their own sections and choices.
        review.MapGet("/api/review-queue-sections", async (HttpContext http, ReviewQueueSectionService sections, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await sections.GetAsync(ct));
        }).AllowRepositoryReview();
        review.MapPut("/api/review-queue-sections", async (ReviewQueueSectionPreferencesUpdate update, ReviewQueueSectionService sections,
                CancellationToken ct) => Results.Ok(await sections.SetAsync(update, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024)).AllowRepositoryReview();

        // GitHub #284: the digest a review chaser would send now, not sent: ?team=org/team, or ?login= (default the viewer). A team the
        // viewer is not in, or another person's digest, needs instance-wide access.
        review.MapGet("/api/review-chasers/preview", async (string? team, string? login, ReviewChaserService chasers, ReviewReadScope reads,
            ReviewViewer viewer, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!string.IsNullOrWhiteSpace(team))
            {
                var key = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new BadRequestException("team is org/team.");
                if (!viewer.Teams.Any(t => ReviewTriggerSnapshot.NormalizeTeam(t) == key))
                    RequireInstance(reads, viewer, "Another team's review chaser");
                return Results.Ok(await chasers.PreviewTeamAsync(key, ct));
            }

            var who = login?.Trim().TrimStart('@') is { Length: > 0 } named && !named.Equals("me", StringComparison.OrdinalIgnoreCase) ? named : viewer.Login;
            if (!who.Equals(viewer.Login, StringComparison.OrdinalIgnoreCase))
                RequireInstance(reads, viewer, "Another person's review chaser");
            return Results.Ok(await chasers.PreviewPersonalAsync(who, ct));
        }).AllowRepositoryReview();

        var gates = review.MapGroup("/api/review-gates/{id:guid}");
        gates.MapPost("/assign", async (Guid id, GateAssignRequest? request, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.AssignAsync(id, request?.Login, ct)))
            .AllowRepositoryReview();
        gates.MapPost("/pass", async (Guid id, GatePassRequest request, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.PassAsync(id, request.Reason, ct)))
            .AllowRepositoryReview();
        gates.MapPost("/decision", async (Guid id, GateDecisionRequest request, HttpContext http, ReviewService service, CancellationToken ct) =>
            ByoaRequest.OkWithApprovalHint(http, await service.DecideAsync(id, request, ct)))
            .AllowRepositoryReview();
        // GitHub #370: takes an approval back until the pull request is merged.
        gates.MapPost("/undo", async (Guid id, ReviewService service, CancellationToken ct) => Results.Ok(await service.UndoDecisionAsync(id, ct)))
            .AllowRepositoryReview();
        // GitHub #288: the PR's author pings whoever the open gate waits on (assignee, else the gate team's chaser channel).
        gates.MapPost("/nudge", async (Guid id, ReviewService service, Antiphon.Server.Application.Review.Chasers.ReviewChaserService chasers,
            CancellationToken ct) => Results.Ok(await chasers.NudgeAsync(await service.GetQueueItemAsync(id, ct), service.GetViewer().Login, ct)))
            .AllowRepositoryReview();

        review.MapGet("/api/review-me", (ReviewService service) => Results.Ok(service.GetViewer()))
            .AllowRepositoryReview();

        // GitHub #97: the viewer's own saved code-host login. The key is the viewer, never a field of the body.
        review.MapGet("/api/me/identities", (HttpContext http, ReviewViewerIdentityService identities) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(identities.Get());
        }).AllowRepositoryReview();
        review.MapPut("/api/me/identities", (HttpContext http, ReviewViewerIdentityUpdate update, ReviewViewerIdentityService identities) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(identities.Put(update));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4 * 1024)).AllowRepositoryReview();

        // GitHub #218: the viewer's own preferences (deck generation never or lazy; it only lowers the policy's setting).
        review.MapGet("/api/review-preferences", async (HttpContext http, ReviewPreferenceService preferences, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await preferences.GetAsync(ct));
        }).AllowRepositoryReview();
        review.MapPut("/api/review-preferences", async (ReviewPreferencesUpdate update, ReviewPreferenceService preferences, CancellationToken ct) =>
            Results.Ok(await preferences.SetAsync(update, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4 * 1024)).AllowRepositoryReview();
        // GitHub #278 follow-up: the viewer's own summary layout, for the UI's summary preview only.
        review.MapPut("/api/review-preferences/summary-layout", async (ReviewSummaryLayoutPreferenceUpdate update, ReviewPreferenceService preferences,
            CancellationToken ct) => Results.Ok(await preferences.SetSummaryLayoutAsync(update, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024)).AllowRepositoryReview();
        // GitHub #329: how the viewer sees people (avatars, avatar and initials, full names where there is room, or auto).
        review.MapPut("/api/review-preferences/people-display", async (ReviewPeopleDisplayPreferenceUpdate update, ReviewPreferenceService preferences,
            CancellationToken ct) => Results.Ok(await preferences.SetPeopleDisplayAsync(update, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4 * 1024)).AllowRepositoryReview();

        var workflows = review.MapGroup("/api/review-workflows");
        workflows.MapGet("/default", (ReviewWorkflowService service) => Results.Ok(service.GetDefault()))
            .AllowRepositoryReview();
        workflows.MapGet("/steps", (ReviewWorkflowService service) => Results.Ok(service.GetSteps()))
            .AllowRepositoryReview();
        workflows.MapGet("/revisions/{id:guid}", async (Guid id, ReviewService service, CancellationToken ct) =>
            Results.Ok(await service.GetWorkflowRevisionAsync(id, ct)))
            .AllowRepositoryReview();
        workflows.MapPost("/validate", (JsonElement graph, ReviewWorkflowService service) =>
            Results.Ok(service.Validate(ReviewWorkflowService.ReadCandidate(graph))))
            .AllowRepositoryReview()
            .Finally(MapValidationBindingErrors);

        // Code host polling (design 8.5): the settings and the last pass; a pass on demand, even with the timer off.
        var polling = review.MapGroup("/api/review-polling");
        polling.MapGet("/", async (ReviewPollingState state, IOptions<ReviewPollingSettings> settings, ReviewReadScope reads,
            ReviewTriggerSnapshot policy, ReviewViewer viewer, CancellationToken ct) =>
        {
            var effective = await EnrolledPollingSettingsAsync(settings.Value, policy, ct);
            return Results.Ok(state.ToDto(effective, await PollingScopeAsync(effective, reads, viewer, ct)));
        }).AllowRepositoryReview();
        polling.MapPost("/poll", async (ReviewPoller poller, ReviewPollingState state, IOptions<ReviewPollingSettings> settings,
            ReviewTriggerSnapshot policy, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(PollTimeout);
            var effective = await EnrolledPollingSettingsAsync(settings.Value, policy, budget.Token);
            var scope = await PollingScopeAsync(effective, reads, viewer, budget.Token);
            try
            {
                await poller.PollOnceAsync("manual", scope, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Still waiting for a pass already running: the DTO says one is running.
            }

            return Results.Ok(state.ToDto(effective, scope));
        }).AllowRepositoryReview();
    }

    private static async Task<ReviewPollingSettings> EnrolledPollingSettingsAsync(ReviewPollingSettings settings,
        ReviewTriggerSnapshot policy, CancellationToken ct) => new()
    {
        Enabled = settings.Enabled, IntervalSeconds = settings.IntervalSeconds, CommandPrefix = settings.CommandPrefix,
        SyncThreads = settings.SyncThreads, Repos = policy.PollingRepositories(await policy.GetAsync(ct)).ToList(),
    };

    // Admission is per handler so a new review route starts with instance-wide access.
    private static RouteHandlerBuilder AllowRepositoryReview(this RouteHandlerBuilder endpoint) =>
        endpoint.WithMetadata(new RepositoryReviewEndpoint());

    /// <summary>A trace export as an inline download (GitHub #112, #147).</summary>
    internal static IResult TraceDocument(HttpContext http, ReviewTraceDocument document)
    {
        http.Response.Headers.ContentDisposition = $"inline; filename=\"{document.FileName}\"";
        return Results.Text(document.Content, $"{document.ContentType}; charset=utf-8");
    }

    /// <summary>GitHub #133: the finding responses that count as approving (a dismissal, a cleared blocker).</summary>
    internal static bool IsApprovingResponse(ReviewFindingAction action) =>
        action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker;

    private static async Task<IReadOnlyDictionary<ReviewPollingRepo, string>?> PollingScopeAsync(
        ReviewPollingSettings settings, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct)
    {
        if (reads.HasInstanceScope(viewer))
            return null;

        var grants = new Dictionary<ReviewPollingRepo, string>();
        foreach (var repo in ReviewPollingState.ConfiguredRepositories(settings))
        {
            var key = await reads.GrantedRepositoryKeyAsync(viewer, repo.Host, repo.Repo.Trim(), ct);
            if (key is not null)
                grants.Add(repo, key);
        }
        return grants;
    }

    /// <summary>How long <c>POST /api/review-polling/poll</c> waits for its pass; a cut-short pass records the repos it reached.</summary>
    public static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(90);

    private static void MapValidationBindingErrors(EndpointBuilder endpoint)
    {
        var bindAndValidate = endpoint.RequestDelegate
            ?? throw new InvalidOperationException("Workflow validation has no request delegate.");
        endpoint.RequestDelegate = async context =>
        {
            try
            {
                await bindAndValidate(context);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status400BadRequest && !context.Response.HasStarted)
            {
                throw InvalidWorkflowJson();
            }

            // Outside Development, the binder can set 400 without writing a response.
            if (context.Response is { StatusCode: StatusCodes.Status400BadRequest, HasStarted: false })
                throw InvalidWorkflowJson();
        };
    }

    private static BadRequestException InvalidWorkflowJson() =>
        new("Expected a valid JSON workflow graph within the supported nesting depth.", "invalid_workflow_json");

    /// <summary>GitHub #116: <c>status=Queued,Running</c> or <c>status=Queued&amp;status=Running</c>; blank entries are skipped.</summary>
    private static List<ReviewRunStatus> ParseStatuses(string[]? values) =>
        (values ?? [])
            .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(v => ParseEnum<ReviewRunStatus>("status", v)!.Value)
            .Distinct()
            .ToList();

    private static bool ParseBool(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (bool.TryParse(value.Trim(), out var parsed))
            return parsed;
        throw new ValidationException(name, $"{name} must be true or false.");
    }

    private static T? ParseEnum<T>(string name, string? value) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(value, out _))
            return parsed;
        throw new ValidationException(name, $"{name} must be one of {string.Join(", ", Enum.GetNames<T>())}.");
    }
}

/// <summary>The pack handler enforces its own task credential when a GitHub cookie is absent.</summary>
internal sealed class ReviewerTaskPackEndpoint;
