using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.Application;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Local single-writer decision cases. Table and NOWAIT lock semantics stay on PostgreSQL.</summary>
internal sealed class InMemoryDecisionQuestionFixture
{
    private readonly InMemoryDatabase _database = new();
    private readonly AgentSession _session = new() { Id = Guid.NewGuid(), Status = SessionStatus.Running };

    public InMemoryDecisionQuestionFixture(string root)
    {
        var id = Guid.NewGuid();
        var policy = InternalDecisionPolicy.Normalize(InternalDecisionFixtures.Sample(),
            AgentTaskRole.Code, WorkspaceMode.Worktree,
            InternalDecisionFixtures.ManualGrantor(), InternalDecisionFixtures.GrantedAt)!;
        var json = InternalDecisionPolicy.Serialize(policy);
        SeedTask = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "Question fixture", Goal = "Repair shell quoting.",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.High,
            Workspace = WorkspaceMode.Worktree, WorkingDirectory = root, WorktreePath = root,
            Status = AgentTaskStatus.Working, AgentSessionId = _session.Id, Attempt = 1,
            InternalDecisionPolicyJson = json, InternalDecisionPolicyHash = InternalDecisionPolicy.Hash(json),
        };
        Tasks = _database.Table(new InMemoryRows<AgentTask>(row => row.Id), row => row.Id);
        Questions = _database.Table(new InMemoryRows<AgentTaskDecisionQuestion>(row => row.Id), row => row.Id);
        Events = _database.Table(new InMemoryRows<AgentTaskEvent>(row => row.Id), row => row.Id);
        Tasks.Insert(SeedTask);
    }

    public AgentTask SeedTask { get; }
    public AgentTaskService.Caller Caller => new(SeedTask, _session.Id, SeedTask.WorkingDirectory);
    public InMemoryRows<AgentTask> Tasks { get; }
    public InMemoryRows<AgentTaskDecisionQuestion> Questions { get; }
    public InMemoryRows<AgentTaskEvent> Events { get; }

    public AgentTaskDecisionQuestionService CreateService()
    {
        var unitOfWork = _database.OpenUnitOfWork();
        return new(new Store(this, unitOfWork), unitOfWork, new LocalOnlyWorkspace());
    }

    private sealed class Store : IAgentTaskDecisionQuestionStore
    {
        private readonly InMemoryDecisionQuestionFixture _fixture;
        private readonly InMemoryRowLocks _locks;
        private readonly List<(AgentTaskDecisionQuestion Question, AgentTaskEvent Evidence)> _pending = [];

        public Store(InMemoryDecisionQuestionFixture fixture, InMemoryUnitOfWork unitOfWork)
        {
            _fixture = fixture;
            _locks = new InMemoryRowLocks(unitOfWork);
            unitOfWork.Participate(Flush, _pending.Clear);
        }

        public async Task<AgentTask?> LockTaskAndBindingsAsync(Guid taskId, CancellationToken ct) =>
            await _locks.LockAsync<AgentTask>(taskId, ct) ? _fixture.Tasks.FirstOrDefault(row => row.Id == taskId) : null;

        public Task<AgentSession?> LockSessionForReadAsync(Guid? sessionId, CancellationToken ct) =>
            throw new NotSupportedException("The decision fixture covers local workspaces only.");

        public Task<bool> WasBoundAsync(Guid taskId, Guid? sessionId, CancellationToken ct) =>
            Task.FromResult(_fixture.Questions.Any(row => row.AgentTaskId == taskId && row.AgentSessionId == sessionId)
                || _fixture.Events.Any(row => row.AgentTaskId == taskId && row.AgentSessionId == sessionId
                    && row.Type == AgentTaskEventType.Dispatched));

        public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_fixture._session.Id == sessionId && _fixture._session.Status == SessionStatus.Running);

        public Task<int> CountActiveBindingsAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_fixture.Tasks.Snapshot().Count(row => row.AgentSessionId == sessionId
                && row.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Blocked));

        public Task<AgentTaskDecisionQuestion?> FindQuestionAsync(Guid taskId, int attempt, Guid requestId, CancellationToken ct) =>
            Task.FromResult(_fixture.Questions.FirstOrDefault(row =>
                row.AgentTaskId == taskId && row.Attempt == attempt && row.RequestId == requestId));

        public void AddQuestion(AgentTaskDecisionQuestion question, AgentTaskEvent evidence) => _pending.Add((question, evidence));
        public bool IsLockContention(Exception exception) => false;

        private void Flush()
        {
            foreach (var (question, evidence) in _pending)
            {
                _fixture.Questions.Insert(question);
                _fixture.Events.Insert(evidence);
            }
            _pending.Clear();
        }
    }

    private sealed class LocalOnlyWorkspace : ITaskWorkspaceContextReader
    {
        public Task<TaskWorkspaceContext> ResolveAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskWorkspaceContext> RequireRemoteExecutionAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
    }
}
