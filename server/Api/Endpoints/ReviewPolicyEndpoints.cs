using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Learn;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #160: review policy as layered data. Stored org, team and workflow graph layers (with revisions and diffs), the
/// effective policy a run was stamped with (every value with its source layer), and a preview for a repo, team and graph.
/// </summary>
public static class ReviewPolicyEndpoints
{
    /// <summary>CARD-2338 S4: the exact repo base a repo-lock download was built at.</summary>
    public const string RepoLockBaseHeader = "X-Antiphon-Repo-Lock-Base";

    /// <summary>CARD-2338 S4: the context (the ordered layers below the repo root) a repo-lock download was built for.</summary>
    public const string RepoLockContextHeader = "X-Antiphon-Repo-Lock-Context";

    public static void MapReviewPolicyEndpoints(this WebApplication app)
    {
        var policy = app.MapGroup("/api/review-policy").WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        policy.MapGet("/layers", async (ReviewPolicyService service, CancellationToken ct) => Results.Ok(await service.ListLayersAsync(ct)));

        policy.MapGet("/layers/{scope}/{key}", async (string scope, string key, ReviewPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.GetLayerAsync(scope, key, ct)));

        policy.MapPut("/layers/{scope}/{key}", async (string scope, string key, ReviewPolicyLayerWriteRequest request, ReviewPolicyService service,
            CancellationToken ct) =>
        {
            var result = await service.WriteLayerAsync(scope, key, request, ct);
            return result.Activation is { } hold ? Results.Accepted(value: hold) : Results.Ok(result);
        });

        policy.MapDelete("/layers/{scope}/{key}", async (string scope, string key, string? reason, ReviewPolicyService service, CancellationToken ct) =>
        {
            var hold = await service.DeleteLayerAsync(scope, key, reason, ct);
            return hold is null ? Results.NoContent() : Results.Accepted(value: hold);
        });

        policy.MapGet("/layers/{scope}/{key}/revisions", async (string scope, string key, ReviewPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.RevisionsAsync(scope, key, ct)));

        policy.MapGet("/layers/{scope}/{key}/diff", async (string scope, string key, int? from, int? to, ReviewPolicyService service,
            CancellationToken ct) => Results.Ok(await service.DiffAsync(scope, key, from, to, ct)));

        policy.MapPost("/preview", async (ReviewPolicyPreviewRequest request, ReviewPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.PreviewAsync(request, ct)));

        app.MapGet("/api/review-runs/{id:guid}/policy", async (Guid id, ReviewPolicyService service, CancellationToken ct) =>
                Results.Ok(await service.GetRunPolicyAsync(id, ct)))
            .WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        // GitHub #178: the effective configuration of every kind (checks, prompts, workflow, models, policy) with the layer that set
        // each value: a run's (from its stamp), a preview's (what a run would get now), and a diff of two.
        app.MapGet("/api/review-runs/{id:guid}/config", async (Guid id, ReviewEffectiveConfigService service, CancellationToken ct) =>
                Results.Ok(await service.GetRunAsync(id, ct)))
            .WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        // CARD-2338 S4: the repo root's sources.lock as Antiphon writes it for the run's exact base and stamped layers, as a download. Read only:
        // the repository owner saves the bytes to .antiphon/review/sources.lock and commits them through the repo's review.
        app.MapGet("/api/review-runs/{id:guid}/config/repo-lock", async (Guid id, HttpContext http, ReviewEffectiveConfigService service, CancellationToken ct) =>
            {
                var export = await service.GetRunRepoLockAsync(id, ct);
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers[RepoLockBaseHeader] = export.BaseSha;
                http.Response.Headers[RepoLockContextHeader] = export.Context;
                return Results.File(System.Text.Encoding.UTF8.GetBytes(export.Text), "application/yaml", ReviewBundleLayout.LockFile);
            })
            .WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        // GitHub #202: one check by id (its definition, source layer, full text, recent runs and rates), and with runId why that run selected
        // it and its result there. A repo-layer check is read only through a run the viewer can read.
        app.MapGet("/api/review-checks/{id}", async (string id, Guid? runId, HttpContext http, ReviewCheckDetailService service, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await service.GetAsync(id, runId, ct));
            })
            .WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        var config = app.MapGroup("/api/review-config").WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        config.MapPost("/preview", async (ReviewConfigPreviewRequest request, ReviewEffectiveConfigService service, CancellationToken ct) =>
            Results.Ok(await service.PreviewAsync(request, ct)));

        config.MapPost("/diff", async (ReviewConfigDiffRequest request, ReviewEffectiveConfigService service, CancellationToken ct) =>
            Results.Ok(await service.DiffAsync(request, ct)));

        // GitHub #181: the final prompt of every node down to the text sent, each piece labelled with its source: a run's (from its stored
        // calls), a preview's (what a run would send now), a diff of two; and change by prompt: a change asked for in words, turned into an
        // anchored patch in the right layer by the change agent, and opened as a pull request on confirmation.
        app.MapGet("/api/review-runs/{id:guid}/prompts", async (Guid id, ReviewFinalPromptService service, CancellationToken ct) =>
                Results.Ok(await service.GetRunAsync(id, ct)))
            .WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        config.MapPost("/prompts", async (ReviewFinalPromptPreviewRequest request, ReviewFinalPromptService service, CancellationToken ct) =>
            Results.Ok(await service.PreviewAsync(request, ct)));

        config.MapPost("/prompts/diff", async (ReviewFinalPromptDiffRequest request, ReviewFinalPromptService service, CancellationToken ct) =>
            Results.Ok(await service.DiffAsync(request, ct)));

        var changes = app.MapGroup("/api/review-prompt-changes").WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        changes.MapGet("", async (Guid? runId, string? repo, ReviewPromptChangeService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(runId, repo, ct)));

        changes.MapGet("/{id:guid}", async (Guid id, ReviewPromptChangeService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(id, ct)));

        changes.MapPost("", async (ReviewPromptChangeCreateRequest request, ReviewPromptChangeService service, CancellationToken ct) =>
            Results.Ok(await service.CreateAsync(request, ct)));

        changes.MapPost("/{id:guid}/confirm", async (Guid id, ReviewPromptChangeConfirmRequest? request, ReviewPromptChangeService service,
            CancellationToken ct) => Results.Ok(await service.ConfirmAsync(id, request ?? new ReviewPromptChangeConfirmRequest(), ct)));

        // GitHub #191: the learn workflow on request (a finding's, a repo's or every repo's new learn signals become check and prompt change
        // proposals on the narrowest layer, opened as one pull request per layer), and the proposals it made.
        var learn = app.MapGroup("/api/review-learn").WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        learn.MapPost("/runs", async (ReviewLearnRunRequest? request, ReviewLearnService service, CancellationToken ct) =>
            Results.Ok(await service.RunAsync(request ?? new ReviewLearnRunRequest(), ct)));

        // GitHub #372: a rule a person wrote on a finding goes on the rule changes page; no model call.
        learn.MapPost("/suggestions", async (ReviewLearnSuggestionRequest request, ReviewLearnService service, CancellationToken ct) =>
            Results.Ok(await service.SuggestAsync(request, ct)));

        learn.MapGet("/proposals", async (string? repo, string? status, Guid? learnRunId, ReviewLearnService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(repo, status, learnRunId, ct)));

        // GitHub #204: one proposal with its A/B table (a proposal evaluated in place has no pull request to carry it).
        learn.MapGet("/proposals/{id:guid}", async (Guid id, ReviewLearnService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(id, ct)));

        // GitHub #192: the A/B eval gate on one proposal: start its A/B, or score and decide it (merge or gate) once its runs are done.
        learn.MapPost("/proposals/{id:guid}/eval", async (Guid id, ReviewLearnEvalService service, CancellationToken ct) =>
            Results.Ok(await service.EvalAsync(id, ct)));

        // The rule changes page: the proposals with the disputes behind them and what happened to their checks since, and a person's actions.
        learn.MapGet("/changes", async (string? repo, ReviewRuleChangeService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(repo, ct)));

        learn.MapPost("/proposals/{id:guid}/decision", async (Guid id, ReviewRuleChangeDecisionRequest request, ReviewRuleChangeService service,
            CancellationToken ct) => Results.Ok(await service.DecideAsync(id, request, ct)));

        learn.MapPost("/proposals/{id:guid}/pull-request", async (Guid id, ReviewRuleChangeService service, CancellationToken ct) =>
            Results.Ok(await service.OpenPullRequestAsync(id, ct)));

        learn.MapPut("/proposals/{id:guid}/text", async (Guid id, ReviewRuleChangeEditRequest request, ReviewRuleChangeService service,
            CancellationToken ct) => Results.Ok(await service.EditAsync(id, request, ct)));

        // GitHub #204: classify the replies on Antiphon's findings that have no learn signal yet (recorded before #190); idempotent, admin only.
        learn.MapPost("/backfill", async (ReviewLearnBackfillRequest? request, ReviewLearnBackfillService service, CancellationToken ct) =>
            Results.Ok(await service.BackfillAsync(request ?? new ReviewLearnBackfillRequest(), ct)));
    }
}
