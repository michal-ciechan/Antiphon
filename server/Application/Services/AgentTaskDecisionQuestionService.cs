using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

public sealed class AgentTaskDecisionQuestionService(
    IAgentTaskDecisionQuestionStore store, IUnitOfWork unitOfWork, ITaskWorkspaceContextReader workspace,
    IEventBus? eventBus = null, TimeProvider? timeProvider = null,
    ISessionRunnerDirectory? runners = null)
{
    public async Task<InternalDecisionQuestionResponse> CheckAsync(Guid taskId,
        InternalDecisionQuestionRequest request, AgentTaskService.Caller caller, CancellationToken ct)
    {
        // This is a worker-self operation, not the usual permission to delegate another task.
        if (caller.CapabilityId is not null || (caller.Task is null && caller.SessionId is null)
            || (caller.Task is not null && caller.Task.Id != taskId))
            throw new ForbiddenException("Only this task's worker may ask an internal decision question.",
                "decision_question_self_only");

        var normalized = InternalDecisionQuestionPolicy.Normalize(request);
        var canonical = InternalDecisionQuestionPolicy.CanonicalJson(normalized);
        var payloadHash = InternalDecisionPolicy.Hash(canonical);

        // Ordinary concurrent duplicates wait briefly for the first committed answer. A writer
        // that changes state wins or follows this transaction; either way admission is rechecked.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                return await CheckLockedAsync(taskId, normalized, canonical, payloadHash, caller, ct);
            }
            catch (Exception ex) when (store.IsLockContention(ex))
            {
                if (attempt == 49)
                    throw new ConflictException("The task binding is changing; retry the question.",
                        "decision_question_stale");
                unitOfWork.Discard();
                await Task.Delay(20, ct);
            }
        }
        throw new InvalidOperationException("The decision question retry loop ended unexpectedly.");
    }

    private async Task<InternalDecisionQuestionResponse> CheckLockedAsync(Guid taskId,
        InternalDecisionQuestionRequest normalized, string canonical, string payloadHash,
        AgentTaskService.Caller caller, CancellationToken ct)
    {
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var task = await store.LockTaskAndBindingsAsync(taskId, ct)
            ?? throw new ConflictException("The task no longer exists.", "decision_question_stale");

        if (caller.Task is null && caller.SessionId != task.AgentSessionId)
        {
            // A session credential from another task is an identity failure. A previously
            // recorded binding of this session to this task is a stale attempt instead.
            if (await store.WasBoundAsync(taskId, caller.SessionId, ct))
                throw new ConflictException("The worker session changed.", "decision_question_stale");
            throw new ForbiddenException("This session is not this task's worker.",
                "decision_question_self_only");
        }
        if (caller.Task is not null && caller.SessionId != task.AgentSessionId)
            throw new ConflictException("The worker session changed.", "decision_question_stale");

        if (task.Attempt != normalized.Attempt
            || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
            || task.AgentSessionId is not Guid sessionId)
            throw new ConflictException("This question is not bound to the current active attempt.",
                "decision_question_stale");

        if (!await store.IsRunningAsync(sessionId, ct))
            throw new ConflictException("The worker session is not live.", "decision_question_stale");
        if (await store.CountActiveBindingsAsync(sessionId, ct) != 1)
            throw new ConflictException("The worker session has an ambiguous task binding.",
                "decision_question_stale");

        var prior = await store.FindQuestionAsync(taskId, task.Attempt, normalized.RequestId, ct);
        if (prior is not null)
        {
            if (prior.CanonicalPayloadJson != canonical)
                throw new ConflictException("This request id was already used for another question.",
                    "decision_question_changed");
            await transaction.CommitAsync(ct);
            return new InternalDecisionQuestionResponse(prior.Id, prior.Disposition,
                prior.Reason, prior.GrantId, prior.Answer);
        }

        var policy = task.InternalDecisionPolicyJson is null
            ? null : InternalDecisionPolicy.ReadStored(task.InternalDecisionPolicyJson);
        var root = task.WorktreePath ?? task.RepoPath ?? task.WorkingDirectory;
        var result = task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            ? await EvaluateRemoteAsync(task, policy, normalized, ct)
            : InternalDecisionQuestionPolicy.Evaluate(policy, normalized, root);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var question = new AgentTaskDecisionQuestion
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Attempt = task.Attempt,
            AgentSessionId = sessionId, RequestId = normalized.RequestId,
            CanonicalPayloadJson = canonical, PayloadHash = payloadHash,
            PolicyVersion = policy?.Version, PolicyHash = task.InternalDecisionPolicyHash,
            GrantId = result.GrantId, Disposition = result.Disposition,
            Reason = result.Reason, Answer = result.Answer, CreatedAt = now,
        };
        store.AddQuestion(question, new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId,
            Type = AgentTaskEventType.DecisionQuestion,
            Detail = $"Question {question.Id:D}: {result.Disposition} ({result.Reason}; grant={result.GrantId ?? "none"})",
            At = now,
        });
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        if (eventBus is not null)
            await eventBus.PublishToAllAsync("AgentTaskChanged",
                new { taskId, rootId = task.RootTaskId }, ct);
        return result with { QuestionId = question.Id };
    }

    private async Task<InternalDecisionQuestionResponse> EvaluateRemoteAsync(AgentTask task,
        StoredInternalDecisionPolicy? policy, InternalDecisionQuestionRequest question, CancellationToken ct)
    {
        var context = await workspace.RequireRemoteExecutionAsync(task, ct);
        InternalDecisionQuestionResponse Held() => new(question.RequestId, InternalDecisionDisposition.NeedsHuman,
            "ref_only_remote_path_verification_required", question.GrantId, null);
        // The task is already locked. Keep its session custody stable while the bounded,
        // read-only observation runs; a different accepted generation is never a grant.
        var session = await store.LockSessionForReadAsync(task.AgentSessionId, ct);
        if (session is null || session.Status != SessionStatus.Running
            || session.RunnerId != task.RunnerId || session.RunnerCwd != context.ExecutionDirectory
            || session.RunnerStoreId is not Guid runnerStore || runners?.GetLiveStoreId(task.RunnerId) != runnerStore)
            return Held();
        var paths = question.Paths!.Concat(question.AttributeTargets ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var request = new DecisionPathInspectionRequest(session.Id, runnerStore, session.StartedAt, context.ExecutionDirectory!, paths);
        DecisionPathInspectionResult? observed;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            observed = await runners.Resolve(task.RunnerId).InspectDecisionPathsAsync(request, linked.Token);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or NotSupportedException or System.Text.Json.JsonException
            or ConflictException or ServiceUnavailableException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        { return Held(); }
        if (observed is not { Contained: true, Reason: null, Binding: { } binding }
            || binding.SessionId != request.SessionId || binding.RunnerStoreId != runnerStore
            || !SessionGeneration.Equal(binding.AcceptedStartedAt, request.AcceptedStartedAt)
            || binding.Root != request.Root || binding.Paths is null
            || !binding.Paths.SequenceEqual(paths, StringComparer.Ordinal)
            || runners.GetLiveStoreId(task.RunnerId) != runnerStore)
            return Held();
        return InternalDecisionQuestionPolicy.EvaluateRemote(policy, question, paths.ToHashSet(StringComparer.Ordinal));
    }
}
