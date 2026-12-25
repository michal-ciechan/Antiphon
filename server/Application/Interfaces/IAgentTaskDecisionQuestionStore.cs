using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentTaskDecisionQuestionStore
{
    Task<AgentTask?> LockTaskAndBindingsAsync(Guid taskId, CancellationToken ct);
    Task<AgentSession?> LockSessionForReadAsync(Guid? sessionId, CancellationToken ct);
    Task<bool> WasBoundAsync(Guid taskId, Guid? sessionId, CancellationToken ct);
    Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct);
    Task<int> CountActiveBindingsAsync(Guid sessionId, CancellationToken ct);
    Task<AgentTaskDecisionQuestion?> FindQuestionAsync(Guid taskId, int attempt, Guid requestId, CancellationToken ct);
    void AddQuestion(AgentTaskDecisionQuestion question, AgentTaskEvent evidence);
    bool IsLockContention(Exception exception);
}
